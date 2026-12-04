"""Dashboard API — pending mail overview & AI schedule analysis.

This is the landing page's data source: it returns the emails that need
user action, an AI-generated priority queue, and a quick summary for
real-time polling.
"""
from __future__ import annotations

from datetime import date, datetime, timedelta, timezone
from typing import Any, Optional

from fastapi import APIRouter, Depends
from sqlalchemy import and_, func, select
from sqlalchemy.ext.asyncio import AsyncSession

from app.database import get_db
from app.models.email import MailDirection, UnifiedEmail
from app.models.email_account import EmailAccount
from app.schemas.email import EmailOut
from app.services import mail_sync
from app.services.advisor_config import (
    advisor_conditions,
    global_conditions,
    load_advisor_config,
)
from app.services.schedule_analyzer import (
    analyze_schedule,
    auto_handle_emails,
    get_schedule_candidates,
    mark_handled,
    mark_unhandled,
)

router = APIRouter(prefix="/api/dashboard", tags=["dashboard"])


@router.post("/sync")
async def sync_all_accounts(
    days: int = 1,
    db: AsyncSession = Depends(get_db),
) -> dict:
    """Sync all accounts for recent mail, then trigger AI analysis.

    This is the 'force refresh' endpoint: it pulls new mail from every
    configured account (default: last 1 day) so the dashboard reflects
    the latest inbox state without waiting for IDLE push.
    """
    result = await db.execute(select(EmailAccount))
    accounts = list(result.scalars().all())
    since = date.today() - timedelta(days=days)
    total_synced = 0
    errors: list[dict] = []

    for acct in accounts:
        try:
            count = await mail_sync.sync_account(db, acct, since=since)
            total_synced += count
        except Exception as exc:
            errors.append({"account_id": acct.id, "error": str(exc)[:200]})

    # Kick off AI analysis for any newly imported mail.
    if total_synced > 0:
        try:
            from app.services.analysis_service import manager as analysis_mgr
            for acct in accounts:
                analysis_mgr.start(acct.id)
        except Exception:
            pass  # analysis is best-effort, not blocking

    return {
        "synced": total_synced,
        "accounts": len(accounts),
        "errors": errors,
    }


@router.get("/pending", response_model=list[EmailOut])
async def dashboard_pending(
    account_id: Optional[int] = None,
    db: AsyncSession = Depends(get_db),
) -> list[UnifiedEmail]:
    """Return the emails the advisor is working on, in ranked order.

    Uses exactly the same scope + ranking as ``/schedule`` and the header
    counters, so every priority-queue suggestion resolves to a listed email.
    """
    # Pure read: replied mail is handled at the source (app send / sent-folder
    # sync set handled_at), so no write transaction runs on this polled path.
    advisor = (await load_advisor_config(db)).with_account(account_id)
    return await get_schedule_candidates(db, advisor)


@router.get("/schedule")
async def dashboard_schedule(
    account_id: Optional[int] = None,
    fp: Optional[str] = None,
    refresh: int = 0,
    db: AsyncSession = Depends(get_db),
) -> dict[str, Any]:
    """AI-analyzed schedule & priority queue for the user's advisor scope.

    Clients pass back the ``fingerprint`` they last rendered (``fp``). When the
    analysed window hasn't changed since, the server answers from cache without
    calling the LLM. A cached board that no longer matches the current state is
    returned with ``stale: true`` instead of blocking on the model; the client
    then calls again with ``refresh=1`` to trigger the recompute.
    """
    advisor = (await load_advisor_config(db)).with_account(account_id)
    result = await analyze_schedule(db, advisor, client_fp=fp, force=bool(refresh))
    return {
        "schedule_items": result.schedule_items,
        "priority_queue": result.priority_queue,
        "daily_brief": result.daily_brief,
        "source": result.source,
        "fingerprint": result.fingerprint,
        "unchanged": bool(fp is not None and fp == result.fingerprint),
        "stale": result.stale,
        "analyzed_count": result.analyzed_count,
        "scope": advisor.public(),
    }


@router.post("/{email_id}/handle")
async def handle_email(
    email_id: int,
    db: AsyncSession = Depends(get_db),
) -> dict:
    """Mark an email as handled on the dashboard (dismiss from priority queue)."""
    success = await mark_handled(db, email_id)
    return {"handled": success, "email_id": email_id}


@router.post("/{email_id}/unhandle")
async def unhandle_email(
    email_id: int,
    db: AsyncSession = Depends(get_db),
) -> dict:
    """Undo a handle: clear ``handled_at`` so the mail returns to the board."""
    success = await mark_unhandled(db, email_id)
    return {"unhandled": success, "email_id": email_id}


@router.post("/auto-handle")
async def auto_handle(
    db: AsyncSession = Depends(get_db),
) -> dict:
    """Auto-mark emails that no longer need dashboard attention as handled."""
    count = await auto_handle_emails(db)
    return {"auto_handled": count}


@router.get("/summary")
async def dashboard_summary(
    account_id: Optional[int] = None,
    db: AsyncSession = Depends(get_db),
) -> dict[str, Any]:
    """Quick stats for the dashboard header — designed for frequent polling.

    The headline numbers follow the user's advisor scope (window / importance /
    unread / categories / accounts) so the cards agree with the list below
    them. The unscoped backlog is returned next to them (``global_*``) so the
    UI can show it in parentheses. All counts exclude handled and archived mail.
    """
    advisor = (await load_advisor_config(db)).with_account(account_id)
    scoped = and_(*advisor_conditions(advisor))
    base_cond = tuple(global_conditions())
    if account_id is not None:
        base_cond = base_cond + (UnifiedEmail.account_id == account_id,)

    # Conditional aggregates keep the polled header to one round-trip for the
    # pending-mail counters (scoped + global in the same scan) instead of two.
    # The dashboard polls this endpoint every 10s.
    today_start = datetime.now(timezone.utc).replace(
        hour=0, minute=0, second=0, microsecond=0
    )
    actionable = UnifiedEmail.suggested_action.in_(["reply", "review"])
    urgent = UnifiedEmail.priority_score >= 70
    row = (
        await db.execute(
            select(
                func.count(UnifiedEmail.id)
                .filter(scoped, actionable)
                .label("pending_count"),
                func.count(UnifiedEmail.id)
                .filter(actionable)
                .label("global_pending_count"),
                func.count(UnifiedEmail.id)
                .filter(scoped, actionable, urgent)
                .label("urgent_count"),
                func.count(UnifiedEmail.id)
                .filter(actionable, urgent)
                .label("global_urgent_count"),
                func.count(UnifiedEmail.id)
                .filter(scoped, UnifiedEmail.is_read.is_(False))
                .label("unread_count"),
                func.count(UnifiedEmail.id)
                .filter(UnifiedEmail.is_read.is_(False))
                .label("global_unread_count"),
                func.max(UnifiedEmail.received_at).label("last_mail_at"),
                func.count(UnifiedEmail.id)
                .filter(scoped, UnifiedEmail.received_at >= today_start)
                .label("today_count"),
                func.count(UnifiedEmail.id)
                .filter(UnifiedEmail.received_at >= today_start)
                .label("global_today_count"),
                # Mails the pipeline already sorted today (the "time saved"
                # input). Handled mail is excluded by base_cond, so it is
                # counted separately below. Kept global on purpose: it measures
                # pipeline work, not the advisor's reading scope.
                func.count(UnifiedEmail.id)
                .filter(UnifiedEmail.analyzed_at >= today_start)
                .label("classified_today"),
            ).where(*base_cond)
        )
    ).one()

    # Handled mail is invisible to base_cond (handled_at IS NULL), so it needs
    # its own count — this is the second half of the "time saved" estimate.
    handled_today = (
        await db.execute(
            select(func.count(UnifiedEmail.id)).where(
                UnifiedEmail.direction == MailDirection.INBOX,
                UnifiedEmail.handled_at >= today_start,
            )
        )
    ).scalar_one()

    # Rough, deliberately conservative estimate: sorting one mail by hand costs
    # ~15s (read sender/subject, decide where it belongs), and working through a
    # pending item from the inbox costs ~45s (find it again, re-read, act).
    # Shown in the UI as "minutes saved" with the formula in the tooltip.
    minutes_saved = round(
        (row.classified_today * 15 + handled_today * 45) / 60
    )

    # ---- "this week cleared" report (Monday 00:00 UTC) --------------------
    # The weekly card answers "what did the tool actually clear for me",
    # not just today. ``archived_total`` has no timestamp column, so it is
    # reported as the current archive size; the other counters are bounded
    # to this week.
    week_start = datetime.now(timezone.utc)
    week_start = week_start - timedelta(days=week_start.weekday())
    week_start = week_start.replace(hour=0, minute=0, second=0, microsecond=0)
    week_row = (
        await db.execute(
            select(
                func.count(UnifiedEmail.id)
                .filter(UnifiedEmail.handled_at >= week_start)
                .label("handled_week"),
                func.count(UnifiedEmail.id)
                .filter(
                    UnifiedEmail.has_reply.is_(True),
                    UnifiedEmail.handled_at >= week_start,
                )
                .label("replied_week"),
                func.count(UnifiedEmail.id)
                .filter(UnifiedEmail.is_archived.is_(True))
                .label("archived_total"),
                func.count(UnifiedEmail.id)
                .filter(
                    actionable,
                    UnifiedEmail.handled_at.is_(None),
                    UnifiedEmail.received_at >= week_start,
                )
                .label("new_pending_week"),
                func.count(UnifiedEmail.id)
                .filter(UnifiedEmail.analyzed_at >= week_start)
                .label("classified_week"),
            ).where(UnifiedEmail.direction == MailDirection.INBOX)
        )
    ).one()
    queue_delta_week = week_row.handled_week - week_row.new_pending_week
    minutes_saved_week = round(
        (week_row.classified_week * 15 + week_row.handled_week * 45) / 60
    )

    return {
        "pending_count": row.pending_count,
        "urgent_count": row.urgent_count,
        "unread_count": row.unread_count,
        "today_count": row.today_count,
        # Same numbers without the advisor scope — shown as "（全部 N）".
        "global_pending_count": row.global_pending_count,
        "global_urgent_count": row.global_urgent_count,
        "global_unread_count": row.global_unread_count,
        "global_today_count": row.global_today_count,
        "scope": advisor.public(),
        "last_mail_at": row.last_mail_at.isoformat() if row.last_mail_at else None,
        "classified_today": row.classified_today,
        "handled_today": handled_today,
        "minutes_saved_today": minutes_saved,
        # Weekly "cleared" card.
        "week_start": week_start.date().isoformat(),
        "handled_week": week_row.handled_week,
        "replied_week": week_row.replied_week,
        "archived_total": week_row.archived_total,
        "queue_delta_week": queue_delta_week,
        "classified_week": week_row.classified_week,
        "minutes_saved_week": minutes_saved_week,
    }
