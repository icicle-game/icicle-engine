# Engine Release 安全审查记录：v1.2.1

- **候选代码 Commit**: `dec92614eba425d76ee50057940c46aafbf43992`（含三条合并分支：`fix/engine-security-hardening`、`fix/desktop-window-thread-affinity`、`feat/stress-benchmarks` 及 Release UI 闭包作用域修复）
- **对比基线 Tag**: `v1.2.0`（`fe5204fce9ca55631124c333c44c0488f14ca7dc`，`v1.2.0..dec92614` 共 109 个提交）
- **审查日期 (UTC)**: `2026-12-05`
- **构建环境**: Linux x86_64；`.NET` SDK `11.0.100`、`rustc 1.99.1 (58cf8f9c3)`、`cargo 1.99.1`、`cmake 4.2.3`、`g++ 15.2.0`、`clang 21.1.8`、`llvm-mingw clang 23.1.6`、`node v24.20.0`；全程启用 `DOTNET_CLI_TELEMETRY_OPTOUT=1` 与 `DOTNET_NOLOGO=1`
- **审查人 / 签核人**: `the-loki`（维护者显式批准 `v1.2.1` 版本号、合并范围及下方两条 30 天限时豁免；AI 辅助执行全量扫描与双轴审查）

## 必交证据勾选

- [x] **1. 源码、边界与后门 Diff 复核完成**：
  - 覆盖 4 大审查面（构建/补丁/源生成器；HTTP RPC 256-bit Bearer Token / `0600` `endpoint.json` / 同端口 `Origin` / loopback SSRF / MCP `--read-only` fail-closed / 全量 `RootFs` / `Publish` MSBuild 元字符转义与跳过符号链接；纯 C# 解码器 OOM/溢出与 TOML/WESL/glTF 递归深度上限 / 正则 200 ms 超时；WebGPU 默认开启 Naga 运行时检查且仅引擎自研内置着色器标记 `Trusted = true` / `PipelineCache` 按 `Trusted` 隔离 / `GetMappedPointer` 锁内快照 / `icicle-browser.js` 边界与同源校验 / 原生 DLL 劫持防护 `LoadLibraryExA` + SHA-256 + `set_env` 白名单 + Jolt/Text/miniaudio 溢出与每世界互斥锁）。
  - 双轴代码审查（Standards + Spec）High 与关键 Medium/Low 均已修复闭环。
  - `node --check IcicleEngine/Src/Icicle.Host.Browser/wwwroot/icicle-browser.js`：通过。
  - Trojan Source / 隐蔽 Unicode 扫描：`0` 命中（`IcicleEngine/Tests/` 合法 emoji ZWJ 豁免）。
  - MSBuild 执行钩子：`0` 命中；`.git/hooks/` 自定义钩子：`0` 命中。
  - 危险模式（`UseShellExecute = true`、`[DllImport]`、`eval()`、`new Function()`）：`0` 命中。
  - 离线高信号密钥正则扫描：`0` 命中（注：本机未安装 `gitleaks`，改以等价离线正则覆盖 GitHub/AWS/Google/OpenAI/PEM 私钥模式）。
  - 基础构建门禁：`IcicleEngine.slnx`（Release）、`Icicle.WebRunner`（Release）、`Icicle.Host.Native`（`PublishAot=true`）全部 `0 Warning(s), 0 Error(s)`。
  - 全量测试门禁（`ICICLE_CHECK_BOUNDARIES=1`）：**12/12 套件、`1,288 / 1,288` 通过**（`Architecture` 27、`Audio` 17、`Physics` 54、`Core` 121、`UI` 113、`Text` 58、`Gpu` 44、`Editor` 135、`Importers` 188、`Hosts` 244、`Render` 84、`Cli` 203；`Icicle.UI.Tests` 同步验证 Debug 与 Release 均 `113/113` 通过）。
- [x] **2. 漏洞扫描零阻断**：
  - `NuGetAudit`（`dotnet list IcicleEngine/IcicleEngine.slnx package --vulnerable --include-transitive`，31 项目）：**`0` 漏洞包**。
  - `wgpu-native@6aed5095` `Cargo.lock`（140 crates，`cargo audit` 1,617 条 RustSec 公告）：**`0` CVE**，2 条告警（`pin-project-lite 0.2.17` yanked、`paste 1.0.15` unmaintained `RUSTSEC-2024-0436`），均已登记下方 ≤ 30 天限时豁免。
  - 5 个 C/C++ 原生上游公告核查：`glfw 3.4`（`7b6aead9`）、`miniaudio 0.11.26`（`877ea4a7`）、`freetype VER-2-15-0`（`37515cf5`）、`harfbuzz 15.1.0`（`3df40d9b`，WASM shaper 已禁用；`15.2.0` 畸形字体加固另行跟进）、`JoltPhysics v5.7.0`（`cf16769b`），均无未修复阻断 CVE。
- [x] **3. 零遥测、外联与二进制加固核验通过**：
  - 宿主遥测环境变量：`DOTNET_CLI_TELEMETRY_OPTOUT=1` 全程启用；源码遥测 SDK 扫描：`0` 命中；敏感能力均在 [release-policy.md](../release-policy.md) §3.2 白名单内。
  - 产物 `strings` 遥测 URL 抽检（Linux `.so` + Windows `.dll`）：`0` 命中；Linux `ldd` 全部依赖正常解析。
  - Linux 离仓无头冒烟验收：`./icicle --help`、`./icicle-mcp --help`、`./icicle editor-shot --demo --adapter software --theme glacier --state default` 成功生成 `122 KB` `glacier-default.png`。
  - Linux ELF 加固（4/4 满足 Full RELRO + `BIND_NOW` + `GNU_STACK RW` + `RPATH/RUNPATH=0`）：
    - `libwgpu_native.so`：`232` 符号，SHA-256 `480d58cf3d176108cafbd8bb765a4898c5abc5c4a80e4983212e465f5b91fbfb`
    - `libicicle_desktop.so`：`46` 定义符号（36 个 `icicle_desktop_*` API），SHA-256 `0785e779ee4d10434aae8610c865089183d5dc135529cdbfe2329c1e75d65c77`
    - `libicicle_text.so`：`154` 定义符号（14 个 `itx_*` API），SHA-256 `0cc8932735a59ba389ef5d26171c7dd3d7e2596e890370a6989a304ce54294fe`
    - `libicicle_jolt.so`：`34` 定义符号（32 个 `ij_*` API，含 S6 + O6），SHA-256 `25410871a13eb1f2270af9245a696f8abfecdbddec697ac302af7f1b5e93a885`
  - Windows PE x64 加固与导出符号 1:1 对齐（`llvm-mingw` 静态链接 CRT 辅助库，零外部 MinGW DLL 依赖；4/4 均启用 `DllCharacteristics 0x0160` = `HIGH_ENTROPY_VA | DYNAMIC_BASE | NX_COMPAT`；`icicle_desktop.dll` 已导入 `LoadLibraryExA`）：
    - `wgpu_native.dll`（`12,048,384 B`，232/232 `wgpu*` 导出，补丁逐字节匹配 `wgpu-native.patch` SHA-256 `9c4c40d57bc584e4e45e09e46e2f361fc9d1d403c5796e62d9350b4792d85ab5`）：SHA-256 `040a1574d783660553cbee575bd809bb72edadf6d9411dc78aa705ed60affba9`
    - `icicle_desktop.dll`（`2,633,216 B`，36/36 `icicle_desktop_*` 导出）：SHA-256 `f0cc560ed5b9d0df2c82fb04f48ec0abcabe24e69a549d1cbc25bb03f69b521c`
    - `icicle_text.dll`（`2,306,560 B`，14/14 `itx_*` 导出）：SHA-256 `a3dac06def7d54004cbe74f0001dc447c3b31f11a83d1dda85b9b160c4f26679`
    - `icicle_jolt.dll`（`2,016,768 B`，32/32 `ij_*` 导出，含 S6 + O6）：SHA-256 `df3123ade0a79d4d5f8514d9c76177cc547527835b073ccc4dc3f552fe36ab3f`
  - `.wasm` 最小导入表：
    - `icicle-jolt.wasm`（`552,200 B`，2 imports：`env.emscripten_notify_memory_growth`、`wasi_snapshot_preview1.clock_time_get`）：SHA-256 `f277a89101c911d6c221ca23ceef0bf3dd72f6b1e2d54b590d52e33a472fa826`
    - `icicle-text.wasm`（`936,679 B`，7 imports：`env.emscripten_notify_memory_growth` + 6 个 `wasi_snapshot_preview1.*`）：SHA-256 `28de60c8f828f7589e158cc5a6a1207bc64d3a30f4c120df10c4485c8491e270`
- [x] **4. 供应链完整性与 SBOM 已产出**：
  - 6 个原生上游全部 40 位 commit SHA 锁定且构建缓存洁净校验已启用。
  - `fonts.json` 4/4 内置字体（`Inter.ttf`、`JetBrainsMono.ttf`、`NotoSansSC-GB2312.ttf`、`icicle-icons.ttf`）字节数与 SHA-256 逐字节一致。
  - `Directory.Packages.props` 零第三方运行时 NuGet（仅 1 个开发期 Roslyn `Microsoft.CodeAnalysis.CSharp 5.12.0` + 3 个测试包；已移除未使用的 `Microsoft.Playwright`）。
  - `.github/workflows/ci.yml` 全部 4 个 Action 已锁定 40 位 SHA 且启用 `persist-credentials: false`、`permissions: contents: read`。
  - 双端发行包 `LICENSES/` 均完整包含全部 11 份第三方许可证文件。
  - CycloneDX 1.5 JSON SBOM（`icicle-1.2.1-sbom.cdx.json`）随 GitHub Release 一并发布（由离线脚本基于 `Cargo.lock`、`Directory.Packages.props`、`fonts.json` 与原生产物哈希精确生成）。
- [x] **5. 产物校验已生成（签名说明见备注）**：
  - `SHA256SUMS` 覆盖 `icicle-editor-1.2.1-linux-x64.tar.xz`、`icicle-editor-1.2.1-win-x64.zip` 与 `icicle-1.2.1-sbom.cdx.json`，随 GitHub Release 发布。

## 限时豁免（≤ 30 天，到期日：`2027-01-04` UTC）

| 漏洞 ID | 组件与版本 | 级别 / 类型 | 无补丁或不可达证据 | 缓解措施 | 到期日 (≤30d) | 签字 |
| --- | --- | --- | --- | --- | --- | --- |
| `pin-project-lite#100` (yanked) | `pin-project-lite 0.2.17`（经 `wgpu-native@6aed5095` → `futures-util 0.3.32` 传递依赖） | Warning / `yanked`（soundness） | 仅由上游 `wgpu-native` `Cargo.lock` 锁定；修复版 `0.2.19` 需待升级或独立重锁 `wgpu-native` | 引擎不直接暴露 Rust 异步宏接口，且 `wgpu-native` 仅作受控 C ABI 渲染后端；计划下一版本升级 `wgpu-native` 并重锁 `Cargo.lock` | `2027-01-04` | `the-loki` |
| `RUSTSEC-2024-0436` | `paste 1.0.15`（`wgpu-native@6aed5095` 编译期 proc-macro 传递依赖） | Warning / `unmaintained` | 上游尚无替代修复版本（纯编译期宏，无运行时代码进入最终 `.so`/`.dll`） | 仅在构建 `wgpu_native` 时参与宏展开，无运行期攻击面；随上游 `wgpu-native` 迁移移除 | `2027-01-04` | `the-loki` |

## 结论

- **判定**: `APPROVED`（附上述 2 条 30 天限时豁免，到期未处置将阻断 `2027-01-04` 之后的下一次 Engine Release）
- **备注**:
  1. 本机未配置 GPG 私钥且未安装 `cosign` / `gitleaks` / `syft`，同时当前 GitHub 组织 Actions 因账单限额无法触发云端 `attest-build-provenance`；后续恢复 Actions 账单并补齐 `.github/workflows/release.yml` 后可自动附加签名与构建溯源证明。
  2. Windows 包（`icicle-editor-1.2.1-win-x64.zip`）由本机 `llvm-mingw` + `.NET 11` 交叉编译产出，已完成 PE 头安全属性、依赖表与 1:1 导出符号校验，尚未在 Windows 实机执行交互拖拽回归（对应开放工单 `#973`）。
  3. 引擎仓内自研 `Icicle.Render` / `Icicle.UI` 内置着色器已显式标记 `Trusted = true`（`d8f5c0a4`），外部/用户 WGSL 与 `ShadingModelDefinition.Define` 默认保持 `Trusted = false`（开启 Naga 运行时检查），符合 §3.1 第 4 项规则。
