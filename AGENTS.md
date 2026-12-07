# Solar Launcher 项目协作约定

## Release 与自动更新规范

1. **统一通过发版脚本打包并生成 `latest.json`**
   - 执行发版打包时使用 `scripts/release.ps1`（可传 `-Notes` 或 `-NotesFile` 附带更新日志）。
   - 若同时发布单文件版（`-SingleFile`）与便携版（`.zip`），对同一版本号连续运行脚本，脚本会自动把两侧产物的 SHA-256、文件大小与下载地址合并写入 `publish/latest.json`，并产出 `publish/SHA256SUMS.txt`。
   - 脚本同时会同步更新仓库根目录下的双通道静态清单 `updates/latest.json`（分别维护 `channels.stable` 与 `channels.prerelease`），发版时需将其随 PR 一并提交到 `main`。

2. **上传 GitHub Release 时必须附带 `latest.json`**
   - 将 `publish/latest.json` 与 `publish/SHA256SUMS.txt` 连同安装包产物一起上传到对应版本的 GitHub Release 资产中。
   - 若为正式版（非 Pre-release），确保 Release 正式发布（不要停留在 Draft 状态），否则旧版客户端请求的 `releases/latest/download/latest.json` 会返回 404/403。

3. **保持优先请求静态双通道清单，禁止回退到无缓存直连 `api.github.com`**
   - `Solar.Core.Updates.GitHubReleaseClient` 优先请求仓库内的双通道静态清单 `updates/latest.json`（配合 6 小时冷却与 `ETag` 304 缓存），仅在返回 404 时才按序回退到旧版 `releases/latest/download/latest.json` 与带 `ETag` 的 `api.github.com`，避免触发 60 次/小时的 IP 限流 403。

4. **保留单文件 `.pri` 免疫与更新重命名机制**
   - 保持 `PriBootstrap` 与 `UpdateService` 自动更新后重命名为 `SolarLauncher_<arch>.exe` 的机制，确保单文件版正常加载 `.pri` 资源。
