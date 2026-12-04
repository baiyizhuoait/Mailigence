"""AI advisor scope — which mail the dashboard actually watches.

The advisor board is not "the whole inbox": users pick a window (1/3/7 days),
a scope (all / important / unread), optional categories and mailboxes, and a
per-analysis budget. That choice is stored once on the ``app_settings`` row and
read by *every* dashboard path — the header counters, the pending list and the
LLM prompt — so the numbers on the cards can never disagree with the list
underneath them.
"""
from __future__ import annotations

import hashlib
import json
from dataclasses import dataclass, replace
from datetime import datetime, timedelta, timezone

from sqlalchemy import ColumnElement
from sqlalchemy.ext.asyncio import AsyncSession

from app.models.app_setting import AppSetting
from app.models.email import MailDirection, UnifiedEmail

# Presets offered in the settings UI (the API accepts any 1..30 day value).
WINDOW_PRESETS = (1, 3, 7)
DEFAULT_WINDOW_DAYS = 3
MAX_WINDOW_DAYS = 30

VALID_SCOPES = ("all", "important", "unread")
DEFAULT_SCOPE = "all"
IMPORTANT_THRESHOLD = 70

DEFAULT_MAX_EMAILS = 30
MIN_MAX_EMAILS = 5
MAX_MAX_EMAILS = 100


@dataclass(frozen=True)
class AdvisorConfig:
    """Normalized advisor scope. Immutable so it is safe to share per request."""

    window_days: int = DEFAULT_WINDOW_DAYS
    scope: str = DEFAULT_SCOPE
    categories: tuple[str, ...] = ()
    account_ids: tuple[int, ...] = ()
    max_emails: int = DEFAULT_MAX_EMAILS

    def with_account(self, account_id: int | None) -> "AdvisorConfig":
        """Narrow to a single mailbox (``/dashboard?account_id=`` query param)."""
        if account_id is None:
            return self
        return replace(self, account_ids=(account_id,))

    def public(self) -> dict:
        """Shape echoed to the frontend (range labels, budget hints)."""
        return {
            "window_days": self.window_days,
            "scope": self.scope,
            "categories": list(self.categories),
            "account_ids": list(self.account_ids),
            "max_emails": self.max_emails,
        }

    def filter_hash(self) -> str:
        """Stable hash of the scope — part of the analysis fingerprint.

        Without this, changing the window/categories would keep serving the
        cached brief computed for the previous scope.
        """
        blob = json.dumps(self.public(), sort_keys=True, ensure_ascii=False)
        return hashlib.sha1(blob.encode()).hexdigest()[:16]


def normalize(data: dict | None) -> AdvisorConfig:
    """Coerce untrusted JSON/API input into a valid :class:`AdvisorConfig`."""
    data = data or {}
    try:
        window = int(data.get("window_days", DEFAULT_WINDOW_DAYS))
    except (TypeError, ValueError):
        window = DEFAULT_WINDOW_DAYS
    window = min(MAX_WINDOW_DAYS, max(1, window))

    scope = str(data.get("scope") or DEFAULT_SCOPE)
    if scope not in VALID_SCOPES:
        scope = DEFAULT_SCOPE

    raw_categories = data.get("categories") or []
    categories: list[str] = []
    if isinstance(raw_categories, (list, tuple)):
        for item in raw_categories:
            name = str(item or "").strip()[:64]
            if name and name not in categories:
                categories.append(name)

    raw_accounts = data.get("account_ids") or []
    account_ids: list[int] = []
    if isinstance(raw_accounts, (list, tuple)):
        for item in raw_accounts:
            try:
                aid = int(item)
            except (TypeError, ValueError):
                continue
            if aid > 0 and aid not in account_ids:
                account_ids.append(aid)

    try:
        budget = int(data.get("max_emails", DEFAULT_MAX_EMAILS))
    except (TypeError, ValueError):
        budget = DEFAULT_MAX_EMAILS
    budget = min(MAX_MAX_EMAILS, max(MIN_MAX_EMAILS, budget))

    return AdvisorConfig(
        window_days=window,
        scope=scope,
        categories=tuple(categories[:30]),
        account_ids=tuple(account_ids[:30]),
        max_emails=budget,
    )


def _conditions_from(
    cfg: AdvisorConfig, now: datetime | None = None
) -> list[ColumnElement[bool]]:
    """SQL conditions shared by the counters, the list and the fingerprint."""
    now = now or datetime.now(timezone.utc)
    since = now - timedelta(days=cfg.window_days)
    conds: list[ColumnElement[bool]] = [
        UnifiedEmail.direction == MailDirection.INBOX,
        UnifiedEmail.handled_at.is_(None),
        UnifiedEmail.is_archived.is_(False),
        UnifiedEmail.received_at >= since,
        UnifiedEmail.is_advertisement.is_(False)
        | UnifiedEmail.is_advertisement.is_(None),
    ]
    if cfg.scope == "important":
        conds.append(UnifiedEmail.priority_score >= IMPORTANT_THRESHOLD)
    elif cfg.scope == "unread":
        conds.append(UnifiedEmail.is_read.is_(False))
    if cfg.categories:
        conds.append(UnifiedEmail.category.in_(cfg.categories))
    if cfg.account_ids:
        conds.append(UnifiedEmail.account_id.in_(cfg.account_ids))
    return conds


def advisor_conditions(
    cfg: AdvisorConfig, now: datetime | None = None
) -> list[ColumnElement[bool]]:
    return _conditions_from(cfg, now)


def global_conditions(now: datetime | None = None) -> list[ColumnElement[bool]]:
    """Unscoped "everything still pending" filter (shown as the parenthetical)."""
    now = now or datetime.now(timezone.utc)
    return [
        UnifiedEmail.direction == MailDirection.INBOX,
        UnifiedEmail.handled_at.is_(None),
        UnifiedEmail.is_archived.is_(False),
        UnifiedEmail.is_advertisement.is_(False)
        | UnifiedEmail.is_advertisement.is_(None),
    ]


async def load_advisor_config(db: AsyncSession) -> AdvisorConfig:
    row = await db.get(AppSetting, 1)
    raw = (getattr(row, "advisor_config", "") or "") if row else ""
    if not raw:
        return AdvisorConfig()
    try:
        data = json.loads(raw)
    except ValueError:
        return AdvisorConfig()
    if not isinstance(data, dict):
        return AdvisorConfig()
    return normalize(data)


async def save_advisor_config(db: AsyncSession, data: dict | None) -> AdvisorConfig:
    cfg = normalize(data)
    row = await db.get(AppSetting, 1)
    if row is None:
        row = AppSetting(id=1)
        db.add(row)
    row.advisor_config = json.dumps(cfg.public(), ensure_ascii=False)
    row.updated_at = datetime.now(timezone.utc)
    await db.commit()
    return cfg
