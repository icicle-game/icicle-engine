# Engine Release 安全审查记录：v1.3.0

- **候选代码 Commit**: `d40ff816318fa18ec8255f3d3374999dd1f4f005`（合并 `feat/aot-and-split-publish`：双模式 `aot`/`split` 发布、`icicle patch` 资产与纯 IL 客户程序集联合增量补丁及 ECDSA NIST P-256 签验、iOS/tvOS/MacCatalyst 与 `--no-jit` 无 JIT 配置及 `PureIlInspector` 守卫、Web 强制全量 AOT、打包产物目录由 `baked/` 统一更名为 `content/`）
- **对比基线 Tag**: `v1.2.1`（`26304cc5`，`v1.2.1..d40ff816` 共 7 个提交；`IcicleEngine/Native/` 零变更）
- **审查日期 (UTC)**: `2026-12-05`
- **构建环境**: Linux x86_64；`.NET` SDK `11.0.100`、`node v24.20.0`、`cargo audit`；全程启用 `DOTNET_CLI_TELEMETRY_OPTOUT=1` 与 `DOTNET_NOLOGO=1`
- **审查人 / 签核人**: `the-loki`（维护者显式授权全流程自主执行并发布，沿用 `v1.2.1` 已批准的两条 30 天限时豁免至 `2027-01-04` UTC；AI 辅助执行全量扫描与双轴审查）

## 必交证据勾选

- [x] **1. 源码、边界与后门 Diff 复核完成**：
  - 覆盖双模式发布与热更新增全部安全边界：`PatchManifest` / `PatchSignature`（.NET 11 内置零依赖 `ECDsa` NIST P-256 + SHA-256 IEEE P1363 失败即拒绝验签；`PemEncoding.TryFind` 严格仅接受 SPKI `PUBLIC KEY` PEM，防止误传私钥至 `--pub-key` 嵌入产物；校验 `minEngineVersion <= maxEngineVersion` 且拒绝非字符串类型）、`BundledPatchStore`（全量 `RootFs` 隔离、完整 64 位 SHA-256 常时间 `FixedTimeEquals` 比对、根目录与子项 `LinkTarget` + `ReparsePoint` 符号链接拒绝、拷贝递归深度上限 `32`、备份回滚式目录替换、异常自动释放 `LoadedSplitGame`、捕获 `JsonException` 与 `ArgumentOutOfRangeException` 触发自动回滚、不吞 `OperationCanceledException`、`ReadSceneAsync` 经 `OverlayAssetSource` 读取补丁场景支持外部 `--patch-dir`）、`SplitGameLoader`（`PureIlInspector` 强制 `CorFlags.ILOnly` 且 `ManagedNativeHeaderDirectory.Size == 0`、仅从内存流加载、直读 `RuntimeFeature.IsDynamicCodeCompiled` 无自定义 `AppContext` 绕过、拒绝 `private` 入口成员）、`Publish`（Web 严格仅允许全量 AOT、MSBuild 元字符转义、禁止 DTD/XXE 与符号链接的传递 `<ProjectReference>` 发现且深度上限 `16`、首帧 `ctx.OnStep` 提前健康确认防强杀误回滚）、`Patch`（`--keygen` 私钥 `0600` 原子落盘、拒绝符号链接含悬空链接、兄弟目录原子切换、仅删 `.uid` 不误删未变资产）。
  - 双轴代码审查（`Standards` + `Spec` 并行子代理）捕获的全部硬性违规与关键问题均已修复（`6be201aa`）并补齐回归测试。
  - `node --check IcicleEngine/Src/Icicle.Host.Browser/wwwroot/icicle-browser.js`：通过。
  - Trojan Source / 隐蔽 Unicode 扫描：`0` 命中（`IcicleEngine/Tests/` 合法 emoji ZWJ 豁免）。
  - MSBuild 执行钩子：`0` 命中；`.git/hooks/` 自定义钩子：`0` 命中。
  - 危险模式（`UseShellExecute = true`、`[DllImport]`、`eval()`、`new Function()`）：`0` 命中。
  - 离线高信号密钥正则扫描：`0` 命中（本机未安装 `gitleaks`，采用等价离线正则覆盖 GitHub/AWS/Google/OpenAI/PEM 私钥模式）。
  - 基础构建门禁：`IcicleEngine.slnx`（Release）、`Icicle.WebRunner`（Release）、`Icicle.Host.Native`（`PublishAot=true`）全部 `0 Warning(s), 0 Error(s)`。
  - 全量测试门禁（`ICICLE_CHECK_BOUNDARIES=1`，Release）：**12/12 套件、`1,320 / 1,320` 通过**（`Architecture` 27、`Audio` 17、`Physics` 54、`Text` 58、`Core` 126、`Gpu` 44、`Editor` 135、`UI` 113、`Importers` 188、`Hosts` 249、`Render` 84、`Cli` 225）。
  - Linux 实机 E2E 冒烟验收：验证 `--keygen` `0600`、`--profile split` 真实 R2R 宿主 + 纯 IL `<Name>.Game.dll` 落盘 `content/`（无 `baked/`）、v1 启动、资产+代码联合签名补丁 v2 生效、`bootAttempts: 0` 首帧健康确认、篡改 `content/*.bin` 自动回滚 v1、补丁更新 `startScene` + 外部 `--patch-dir` 加载、`--no-jit` 实机运行全绿。
- [x] **2. 漏洞扫描零阻断**：
  - `NuGetAudit`（`dotnet list IcicleEngine/IcicleEngine.slnx package --vulnerable --include-transitive`，31 项目）：**`0` 漏洞包**。
  - `wgpu-native@6aed5095` `Cargo.lock`（140 crates，`cargo audit` 1,617 条 RustSec 公告）：**`0` CVE**，2 条告警（`pin-project-lite 0.2.17` yanked、`paste 1.0.15` unmaintained `RUSTSEC-2024-0436`），均在 `2027-01-04` UTC 有效豁免期内。
  - 5 个 C/C++ 原生上游（`glfw 3.4`、`miniaudio 0.11.26`、`freetype VER-2-15-0`、`harfbuzz 15.1.0`、`JoltPhysics v5.7.0`）相对 `v1.2.1` 零变更，直接复用经校验原生产物并复核哈希与加固标志。
- [x] **3. 零遥测、外联与二进制加固核验通过**：
  - 宿主遥测环境变量：`DOTNET_CLI_TELEMETRY_OPTOUT=1` 全程启用；源码遥测 SDK 扫描：`0` 命中（`MicroBenchmarks.Core.cs` 仅含基准测试组件标签 `"bench.Telemetry"`）；新增 `SplitGameLoader.cs` 内存流 `AssemblyLoadContext` 已登记至 [release-policy.md](../release-policy.md) §3.2 受审白名单；零内置外联下载器。
  - 产物 `strings` 遥测 URL 抽检（4 Linux `.so` + 4 Windows `.dll`）：`0` 命中；Linux `ldd` 对 `icicle`、`icicle-mcp` 及 4 个引擎 `.so` 全部正常解析。
  - Linux 离仓无头冒烟验收：`./icicle --version`（`icicle 1.3.0`）、`--help`、`patch --help`、`publish --help`、`./icicle-mcp --help`、`./icicle editor-shot --demo --adapter software --theme glacier --state default` 成功生成 `122K` `glacier-default.png`。
  - Linux ELF 加固（4/4 满足 Full RELRO + `BIND_NOW` + `GNU_STACK RW` + `RPATH/RUNPATH=0`，与 `v1.2.1` 逐字节一致）：
    - `libwgpu_native.so`：SHA-256 `480d58cf3d176108cafbd8bb765a4898c5abc5c4a80e4983212e465f5b91fbfb`
    - `libicicle_desktop.so`：SHA-256 `0785e779ee4d10434aae8610c865089183d5dc135529cdbfe2329c1e75d65c77`
    - `libicicle_text.so`：SHA-256 `0cc8932735a59ba389ef5d26171c7dd3d7e2596e890370a6989a304ce54294fe`
    - `libicicle_jolt.so`：SHA-256 `25410871a13eb1f2270af9245a696f8abfecdbddec697ac302af7f1b5e93a885`
  - Windows PE x64 加固与 1:1 导出符号复核（4/4 `DllCharacteristics 0x0160`，与 `v1.2.1` 逐字节一致）：
    - `wgpu_native.dll`（`12,048,384 B`，232/232 `wgpu*`）：SHA-256 `040a1574d783660553cbee575bd809bb72edadf6d9411dc78aa705ed60affba9`
    - `icicle_desktop.dll`（`2,633,216 B`，36/36 `icicle_desktop_*`）：SHA-256 `f0cc560ed5b9d0df2c82fb04f48ec0abcabe24e69a549d1cbc25bb03f69b521c`
    - `icicle_text.dll`（`2,306,560 B`，14/14 `itx_*`）：SHA-256 `a3dac06def7d54004cbe74f0001dc447c3b31f11a83d1dda85b9b160c4f26679`
    - `icicle_jolt.dll`（`2,016,768 B`，32/32 `ij_*`）：SHA-256 `df3123ade0a79d4d5f8514d9c76177cc547527835b073ccc4dc3f552fe36ab3f`
  - `.wasm` 最小导入表：
    - `icicle-jolt.wasm`（`552,200 B`，2 imports）：SHA-256 `f277a89101c911d6c221ca23ceef0bf3dd72f6b1e2d54b590d52e33a472fa826`
    - `icicle-text.wasm`（`936,679 B`，7 imports）：SHA-256 `28de60c8f828f7589e158cc5a6a1207bc64d3a30f4c120df10c4485c8491e270`
- [x] **4. 供应链完整性与 SBOM 已产出**：
  - `fonts.json` 4/4 内置字体 SHA-256 校验通过；零第三方运行时 NuGet（`Directory.Packages.props` 零变更）。
  - 双端发行包 `LICENSES/` 均完整包含全部 11 份第三方许可证文件。
  - CycloneDX 1.5 JSON SBOM（`icicle-1.3.0-sbom.cdx.json`）随 GitHub Release 发布。
- [x] **5. 产物校验已生成**：
  - `SHA256SUMS` 覆盖 `icicle-editor-1.3.0-linux-x64.tar.xz`、`icicle-editor-1.3.0-win-x64.zip` 与 `icicle-1.3.0-sbom.cdx.json`，随 GitHub Release 发布。

## 限时豁免（沿用 `v1.2.1` 已批准条目，到期日：`2027-01-04` UTC）

| 漏洞 ID | 组件与版本 | 级别 / 类型 | 无补丁或不可达证据 | 缓解措施 | 到期日 (<=30d) | 签字 |
| --- | --- | --- | --- | --- | --- | --- |
| `pin-project-lite#100` (yanked) | `pin-project-lite 0.2.17`（经 `wgpu-native@6aed5095` 传递依赖） | Warning / `yanked` | 上游 `wgpu-native` `Cargo.lock` 锁定，待升级重锁 | 引擎不暴露 Rust 异步宏接口，仅通过受控 C ABI 调用渲染后端 | `2027-01-04` | `the-loki` |
| `RUSTSEC-2024-0436` | `paste 1.0.15`（`wgpu-native@6aed5095` 编译期 proc-macro） | Warning / `unmaintained` | 上游尚无替代修复版本（纯编译期宏，无运行期代码） | 仅构建期展开，无运行期攻击面 | `2027-01-04` | `the-loki` |

## 结论

- **判定**: `APPROVED`（附上述 2 条到期日 `2027-01-04` UTC 的 30 天限时豁免）
- **备注**:
  1. 本机未配置 GPG 私钥且未安装 `cosign` / `gitleaks` / `syft`，GitHub 组织 Actions 当前因账单限额不可触发云端 `attest-build-provenance`。
  2. 桌面 `--no-jit` 生成 `<UseMonoRuntime>false</UseMonoRuntime>`、`<UseInterpreter>true</UseInterpreter>`、`<DynamicCodeSupport>false</DynamicCodeSupport>`、`<TieredCompilation>false</TieredCompilation>` 与 `RuntimeFeature.IsDynamicCodeCompiled=false`，并在运行期直读 `RuntimeFeature.IsDynamicCodeCompiled`；iOS/tvOS/MacCatalyst 实际无 JIT 解释执行需在对应 Apple SDK/真机环境构建验证。
  3. 打包产物目录与资产源类型已统一更名为 `content/`（`content/manifest.json`、`icicle.content`、`Content*`）；既有的光照/导航网格烘焙、`BakedMesh` 及既有 CLI 动词 `icicle bake` / `--baked` / `--no-bake` 保持不变以控制变更面。
