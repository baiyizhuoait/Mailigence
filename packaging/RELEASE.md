# 发布 Windows 免安装版

这份清单只涉及三样东西：**本地打包、GitHub Release、Cloudflare Worker**。

`demo.mailigence.online` 那台机器不在本流程范围内——它是独立的隧道服务，
下面的每一步都不会连接、重启或修改它上面的代码。

---

## 0. 一次性前提

| 依赖 | 检查方式 | 用途 |
| --- | --- | --- |
| Node 18+ | `node -v` | 构建前端、部署 Worker |
| .NET Framework 4.x | 存在 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` | 编译托盘启动器，系统自带 |
| 便携版 PostgreSQL | 存在 `.pginstall\pgsql\bin\initdb.exe` | 打包源，不进 Git |
| 后端虚拟环境 | 存在 `backend\.venv\Scripts\python.exe` | 只用于 `pip install --target` |

`npx wrangler login` 只需第一次执行一次。

---

## 1. 改版本号（可选，但建议）

版本号是分散手写的，没有单一来源。发版前统一改这几处：

| 文件 | 位置 | 内容 |
| --- | --- | --- |
| `packaging/build-portable.ps1` | L23 | `[string]$Version = "0.2.0"` |
| `packaging/launcher/Mailigence.cs` | L30-31 | `AssemblyVersion` / `AssemblyFileVersion` |
| `backend/app/main.py` | L223 | `version="0.2.0"` |
| `site/index.html` | L434 | 下载区块的 `VERSION` 行 |
| `site/index.html` | L445 | 终端块的 `Mailigence 0.2.0` |
| `site/index.html` | 下载区块 | 体积 `~75 MB`，英文 markup 与 zh 字典的 `dl.size` 各一处 |

体积以第 2 步产出的 `dist\Mailigence-win64.zip` 实际大小为准。

---

## 2. 打包

```powershell
powershell -ExecutionPolicy Bypass -File packaging\build-portable.ps1
```

产出 `dist\Mailigence-win64.zip`，脚本末尾会打印 **size** 和 **sha256**，
两个值都记下来，第 3 步的 Release 说明要用。

中间产物在 `build\portable\`，已被 `.gitignore` 忽略。

脚本自带三道自检，任何一道不过就直接中断，不会产出坏包：

- 嵌入的 Python 能否 import 全部后端依赖
- `csc` 能否编译启动器
- 前端 `tsc -b && vite build` 是否通过

---

## 3. 建 GitHub Release

1. 打开 `https://github.com/baiyizhuoait/Mailigence/releases/new`
2. **Tag**：只能由字母、数字和 `.` `-` `_` 组成，中文、空格、斜杠都会被 GitHub 拒绝。
   建议先在本地建好再推，网页里直接下拉选择，避免手输：

   ```powershell
   git tag -a v1.0.1 -m "Mailigence 1.0.1 - Windows green build"
   git push origin v1.0.1
   ```

3. **Title**：`Mailigence x.y.z — Windows 绿色版`
4. **说明**里写上体积和 SHA256（第 2 步的输出）
5. 上传 `dist\Mailigence-win64.zip`
6. **附件名必须逐字是 `Mailigence-win64.zip`**，不要带版本号，不要加中文
7. 不要勾 pre-release，不要存成 draft（`releases/latest` 只认已发布、非预发布），点 **Publish release**

---

## 4. 验证（约 30 秒）

```powershell
curl.exe -sI https://mailigence.online/download/Mailigence-win64.zip
curl.exe -s -o NUL -w "%{http_code} %{size_download}`n" -H "Range: bytes=0-1023" https://mailigence.online/download/Mailigence-win64.zip
curl.exe -sL -o "$env:TEMP\mg.zip" https://mailigence.online/download/Mailigence-win64.zip
(Get-FileHash "$env:TEMP\mg.zip" -Algorithm SHA256).Hash
```

期望依次是：

- `200`，且 `Content-Length` 等于本地 zip 的字节数
- `206 1024`（断点续传可用）
- 第 4 行的 hash 与第 2 步输出一致

任一项不符，问题几乎都在第 3 步：附件名写错，或该 Release 不是 latest。

---

## 5. 什么时候才需要重新部署 Worker

```powershell
npx wrangler deploy
```

只有两种情况需要：

- 改了 `site/` 里的页面或文案
- 改了 `worker/index.js`

**换版本不需要部署**：下载路由指向的是
`releases/latest/download/<文件名>`，新 Release 一发布，直链自动就是新文件。

---

## 常见坑

- **别改附件名**：Worker 按名字去取，改名立刻 404（正文是 `File not published yet.`）
- **别打包后又改代码、却上传旧 zip**：SHA256 对不上，用户校验会失败
- **zip 含文件时间戳**：重跑打包脚本 hash 必变，Release 里的校验值要同步更新
- **`wrangler.toml` 的 `name = "mailigence"` 不要动**：一改就是新建一个 Worker，
  而 `mailigence.online` 的自定义域还绑在旧的那个上
- **别把 `.env` 打进包**：打包脚本已排除，不要手动绕过
- **tag 名只能是 ASCII**：`v1.0.0 正式版` 这种会被 GitHub 直接拒绝

---

## 回滚到上一个版本

1. 打开 GitHub 仓库的 Releases 页面，把当前这个 Release 勾成 **pre-release**
   （或直接删除它）
2. `releases/latest` 会指回上一个正式版，直链立刻生效
3. 不需要重新部署 Worker

注意：不要试图通过「重新 Publish 旧 Release」来抢 latest——`latest`
按发布时间判定，旧版本重新发布反而会变成最新的。
