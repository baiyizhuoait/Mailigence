# 演示实例更新手册（给演示机上的 Agent）

> 适用对象：运行 `demo.mailigence.online` 的那台 Windows 小主机上的 Agent。
> 编写日期：2026-12-05。目标提交：`main` 上标题为
> **`feat(demo): let visitors tune the advisor scope and keep demo data fresh`** 的提交。
> 线上当前版本是 `042e5d6`（不含本次功能），更新后以 `git rev-parse HEAD` 为准。

---

## 0. 开始前先自检（1 分钟）

```powershell
cd <仓库根目录>            # 含 docker-compose.yml 与 .env.docker 的那一层
git status --short          # 必须为空；不干净就停下来报告，禁止 reset / checkout 丢弃
docker compose ps           # 三个容器在跑：db / backend / frontend
```

确认这台机器就是演示机：`.env.docker` 里 `DEMO_MODE=1`、`DEMO_ACCESS_TOKEN` 非空，且 Cloudflare Tunnel 指向它。

**不要**在这台机器上执行 `backend\start.ps1`（那是开发机入口，会占用 8000 端口并与容器冲突）。

---

## 1. 拉代码

```powershell
git fetch origin
git pull --ff-only origin main
git log --oneline -3        # 第一行应为本次 feat(demo) 提交
```

- `git pull` 失败（网络/凭据）：停下来报告，**不要**用 zip 覆盖仓库。
- 出现冲突：停下来报告，**不要** merge、不要强推。

---

## 2. 重建并启动（必须 `--build`）

```powershell
docker compose build --no-cache backend frontend
docker compose up -d
docker compose ps
docker compose logs --tail=100 backend
```

为什么必须重建：前端 `dist` 是在 frontend 镜像里 `npm run build` 产出的，不重建就还是旧界面；后端代码也打包在镜像里。

启动时会发生两件事（**都不需要手工操作**）：

1. **数据库自动迁移**：`init_db` 给 `app_settings` 增加 `advisor_config` 列（附加列，不动已有数据）。
2. **演示数据自动保鲜**：最新演示邮件超过约 20 小时 → 自动重播 4 个虚构邮箱 + 约 70 封邮件。当前线上数据是 12-04 播种的，所以本次启动会重播，属正常。

日志里可接受的现象：

- `Demo mode: seeded 4 demo mailboxes` —— 保鲜重播成功。
- `IDLE ... demo.invalid` 相关连接错误 —— 演示邮箱是虚构域名，连不上属预期，不影响页面。
- `pgvector not available` 警告 —— 演示库未装扩展，语义搜索关闭，属预期。

---

## 3. 逐条验收（必须全绿才算完成）

```powershell
$BASE  = "https://demo.mailigence.online"
$TOKEN = "<从 .env.docker 读 DEMO_ACCESS_TOKEN，不要外发>"

curl.exe -s "$BASE/api/health"
curl.exe -s "$BASE/api/dashboard/summary?token=$TOKEN"
curl.exe -s "$BASE/api/settings/advisor?token=$TOKEN"
```

期望结果：

| 检查项 | 期望 |
|---|---|
| `/api/health` | 200，`{"status":"ok"...}` |
| `/api/dashboard/summary` | 含 **`scope`** 与 **`global_pending_count`** 字段（旧版没有 → 说明镜像没换，回第 2 步） |
| 同上 | `pending_count > 0`、`today_count > 0`（保鲜生效，不是空看板） |
| `/api/settings/advisor` | 含 `window_days=3`、`scope="all"`、`max_emails=30`、`matched_count > 0` |

演示可写性验证（这是本次的重点，务必验证）：

1. 访客可改：`PUT /api/settings/advisor` 返回 200
   ```json
   {"window_days":7,"scope":"important","categories":[],"account_ids":[],"max_emails":20}
   ```
   再 `GET /api/dashboard/summary`，`scope.window_days` 应为 7、`pending_count` 应变化。
2. 其它设置仍只读：`PUT /api/settings` → **403**；`POST /api/accounts` → **403**。
3. 恢复默认：`POST /api/demo/reset` → `{"reset":true,"accounts":4}`，随后 `GET /api/settings/advisor` 应回到 `3 / all / 30`，且邮件时间变成"今天"。

浏览器（带 token 打开 `https://demo.mailigence.online/?token=...`）确认：

- 顶部出现「顾问范围：最近 3 天 · 全部邮件」标签，卡片数字后括注「全 N」；
- 设置页「AI 顾问关注范围」**不再置灰**，改动后保存生效，并有一行「演示实例由所有访客共享…点 ⟲ 恢复」提示；
- 左侧顾问卡片三个区块显示完整行、只有左栏一个滚动条（窗口调矮试试）；
- 聊天里提问，回答结束后视图停在回答第一行（不是引用邮件堆的末尾）。

---

## 4. 禁止操作

- **禁止** `docker compose down -v` / `docker volume rm`：会删掉演示库卷和加密密钥，重置后 AI Key 等状态丢失，需要重新配置。
- **禁止** 修改 `.env.docker` 里的 `AI_API_KEY`、`DEMO_ACCESS_TOKEN`；不要把 token 写进日志、截图或提交。
- **禁止** 把开发机的 `backend\.env` 拷到这台机器（会带入真实邮箱凭据配置）。
- **禁止**手动改表结构（启动会自动迁移）。
- **禁止**在这台机器上跑 `pytest` 或压测脚本：会写演示库、消耗演示 AI 额度（20/小时、300/天）。

---

## 5. 回滚（仅在验收失败时）

```powershell
git checkout 042e5d6
docker compose up -d --build
```

- 新加的是**附加列**，旧代码会忽略它，无需回滚数据。
- 回滚后请立刻报告：演示站将失去「顾问关注范围」与新布局，需要产品负责人知晓。

---

## 6. 回执格式（完成后按此报告）

```
1) 版本：<git rev-parse HEAD 的前 7 位>
2) 容器：<docker compose ps 三行状态>
3) health：<status>
4) summary 关键字段：scope=<...> pending_count=<...> today_count=<...> global_pending_count=<...>
5) advisor：window_days=<...> scope=<...> max_emails=<...> matched_count=<...>
6) 可写性：PUT advisor=<200/其它>  PUT settings=<403?>  POST accounts=<403?>
7) reset：<响应体>
8) 截图：仪表盘（含范围标签）+ 设置页顾问区块 + 聊天回答结束位置
9) 异常日志（如有）：<粘贴 docker compose logs backend 最后 30 行>
```

---

## 7. 本次更新包含的用户可见变化（用于判断现象是否正常）

1. **AI 顾问关注范围**（设置 → 数据与 AI）：时间窗口 1/3/7 天、范围（全部 / 仅重要 priority≥70 / 仅未读）、类别多选、邮箱多选、每次分析上限 5–100。保存后顶部统计与待办列表都按该范围计算，并括注全局值。
2. **顶部范围标签**：如「顾问范围：最近 3 天 · 仅重要」。
3. **顾问卡片布局**：三个区块不再各自滚动，整块左栏统一滚动，任何一行都完整显示。
4. **聊天滚动**：回答生成结束后，视图回到该回答的第一行。
5. **演示专属行为**（本次新增）：
   - 仅 `/api/settings/advisor` 允许写入，其余设置接口仍 403；
   - 每次保存顾问范围占用 1 次演示 AI 额度（20/小时、300/天），避免访客刷爆 Key；
   - `⟲` 重置（`POST /api/demo/reset`）会同时恢复默认顾问范围；
   - 后端启动时若最新演示邮件超过约 20 小时，会自动重播数据。
