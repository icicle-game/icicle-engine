# Engine Release 安全审查记录：v1.4.0

- **候选代码 Commit**: `11d93664c5d1a39ae2690657ff83faf8ef7316a5`（合并 `feat/versioned-content-packs`：引入不可变合并资产包 `.icpak` 与 64 位 `Int64` 构建时间戳降序覆盖加载，替换散落 `content/<hash>.bin` + `content/manifest.json`；移除隐式自动回滚并收紧 Fail-Closed 策略；新增 `docs/release-policy.md` §2.3 明确安全审查仅修复已确认安全问题、禁止借审查改动业务逻辑；修复 `icicle new` 模板 `$(IcicleEngineRoot)` 展开）
- **对比基线 Tag**: `v1.3.0`（`50d8576d`，`v1.3.0..11d93664` 共 9 个提交；`IcicleEngine/Native/`、`IcicleEngine/Directory.Packages.props`、`.github/workflows/` 均零变更）
- **审查日期 (UTC)**: `2026-12-05`
- **构建环境**: Linux x86_64；`.NET` SDK `11.0.100`、`node v24.20.0`；全程启用 `DOTNET_CLI_TELEMETRY_OPTOUT=1` 与 `DOTNET_NOLOGO=1`
- **审查人 / 签核人**: `the-loki`（维护者显式授权全程自主完成并发布，沿用 `v1.2.1` / `v1.3.0` 已批准的两条 30 天限时豁免至 `2027-01-04` UTC；AI 辅助执行全量扫描、双轴代码审查与独立安全审计）

## 必交证据勾选

- [x] **1. 源码、边界与后门 Diff 复核完成**：
  - 独立安全审计（`v1.3.0..HEAD`，严格遵循 [release-policy.md](../release-policy.md) §2.3 仅修复已确认安全缺陷、不改动业务逻辑）结果：**`0` Critical / `0` High / `3` Medium / `4` Low**，已于 `6489947c` 全部精准修复并补齐回归测试：
    - `OpenedContentPack.Open` 读取 `.icpak.sig` 增加 `MaxSignatureFileBytes = 4096` 上限并通过 `File.OpenHandle` / `RandomAccess` 校验长度一致后读取（防止超大/稀疏 `.sig` 触发 OOM DoS）；
    - 完善 `BasePackHeaderSha256` 钉扎：仅首个主目录（`content/`）允许免 `.sig` 命中钉扎基础包，且强制校验已挂载集合中实际存在匹配基础包（防止删除 `base-*.icpak` 后降级替换为旧签名包）；禁止在未设 `PublicKeyPem` 时静默忽略 `BasePackHeaderSha256`；
    - `ContentPackSet.OpenPath`、`ContentPackStore.WritePackAtomicAsync`、`ProjectBaker.BakeAsync` 与 `RoslynGameLoader.OpenProjectAsync` 统一显式拒绝目录/文件符号链接（不再借 `HasPacks` 静默回退读取旧 `content/manifest.json`）；
    - `WritePackAtomicAsync` 调整为先原子落盘 `.icpak.sig` 再 `File.Move` 替换 `.icpak`；
    - `SafePackFileNameRegex` 尾部 `$` 改为 `\z`（拒绝尾随 `\n`）；`ContentPackToc.ReadEntries` 与 `OpenedContentPack.ReadVerifiedSliceAsync` 补全 `checked(offset + length)` 越界/溢出校验；
    - `Patch.cs` `PathCmp` 在 Windows 与 macOS 上均采用大小写不敏感比对以防基线包覆写。
  - 双轴代码审查（`Standards` + `Spec` 并行子代理）发现的重复 `icicle bake` 残留旧 `base-*.icpak` 缺陷与未接线 `BakeAsync` `privateKeyPem` 参数同步修复于 `6489947c`；实机 E2E 冒烟捕获的 `$(IcicleEngineRoot)` 展开问题修复于 `7c6680b8`。
  - `node --check IcicleEngine/Src/Icicle.Host.Browser/wwwroot/icicle-browser.js`：通过。
  - Trojan Source / 隐蔽 Unicode 扫描：`0` 命中（`IcicleEngine/Tests/` 合法 emoji ZWJ 豁免）。
  - MSBuild 执行钩子：`0` 命中；`.git/hooks/` 自定义钩子：`0` 命中。
  - 危险模式（`UseShellExecute = true`、`[DllImport]`、`eval()`、`new Function()`、`ShaderRuntimeChecksNone`）：`0` 命中。
  - 离线高信号密钥正则扫描（`v1.3.0..HEAD`）：`0` 命中。
  - 基础构建门禁：`IcicleEngine.slnx`（Release）、`Icicle.WebRunner`（Release）、`Icicle.Host.Native`（`PublishAot=true`）全部 **`0 Warning(s), 0 Error(s)`**。
  - 全量测试门禁（`ICICLE_CHECK_BOUNDARIES=1`，Release）：**12/12 套件、`1,324 / 1,324` 通过**（`Architecture` 27、`Audio` 17、`Physics` 54、`Text` 58、`Core` 130、`Gpu` 44、`Editor` 135、`UI` 113、`Importers` 188、`Hosts` 249、`Render` 84、`Cli` 225）。
  - Linux 实机多包 `.icpak` E2E 冒烟（9/9 通过）：`--keygen` `0600`、`icicle new --template 3d`、`--profile split --timestamp 1796507438000 --pub-key` 单包 `content/base-1796507438000.icpak`（`29,413 B`，零 `.bin` / 零 `manifest.json` / 零 `baked/`）、v1 启动、签名增量包 `patch-1796507439000.icpak` 放入 `content/` 联合更新代码+资产+场景与墓碑删除、累计差分超大 64 位时间戳 `patch-9223372036854775805.icpak`（`> 2^53` `Int64`）经外部 `--patch-dir` 生效、重复时间戳 / 未签名包 / 删除钉扎基础包 / 篡改载荷 4 类全部 fail-closed、`--no-jit` 实机启动通过、重复 `icicle bake` 清理旧 `base-*.icpak`。
- [x] **2. 漏洞扫描零阻断**：
  - `NuGetAudit`（`dotnet list IcicleEngine/IcicleEngine.slnx package --vulnerable --include-transitive`，31/31 项目）：**`0` 漏洞包**。
  - `wgpu-native@6aed5095` 及 5 个 C/C++ 原生上游（`glfw 3.4`、`miniaudio 0.11.26`、`freetype VER-2-15-0`、`harfbuzz 15.1.0`、`JoltPhysics v5.7.0`）相对 `v1.3.0` 零变更（同日 2026-12-05 已在 `v1.3.0` 完成 `cargo audit`：0 CVE，2 条告警仍在 `2027-01-04` UTC 有效豁免期内）。
- [x] **3. 零遥测、外联与二进制加固核验通过**：
  - 宿主 `DOTNET_CLI_TELEMETRY_OPTOUT=1` 全程启用；源码网络/遥测/子进程/动态加载扫描全部位于 [release-policy.md](../release-policy.md) §3.2 受审白名单内（无新增能力调用点，零内置外联下载器）。
  - 产物 `strings` 遥测域名抽检（4 Linux `.so` + 4 Windows `.dll`）：`0` 命中；Linux `ldd` 对 `icicle`、`icicle-mcp` 及 4 个引擎 `.so` 全部正常解析。
  - Linux 离仓无头冒烟：`./icicle --version`（`icicle 1.4.0`）、`--help`、`publish --help` / `patch --help`（均包含 `--timestamp`）、`./icicle-mcp --help`、`./icicle editor-shot --demo --adapter software --theme glacier --state default` 成功生成 `122K` `glacier-default.png`。
  - Linux ELF 加固（4/4 满足 Full RELRO + `BIND_NOW` + `GNU_STACK RW` + `rpath=0`，与 `v1.3.0` 逐字节一致）：
    - `libwgpu_native.so`：`480d58cf3d176108cafbd8bb765a4898c5abc5c4a80e4983212e465f5b91fbfb`
    - `libicicle_desktop.so`：`0785e779ee4d10434aae8610c865089183d5dc135529cdbfe2329c1e75d65c77`
    - `libicicle_text.so`：`0cc8932735a59ba389ef5d26171c7dd3d7e2596e890370a6989a304ce54294fe`
    - `libicicle_jolt.so`：`25410871a13eb1f2270af9245a696f8abfecdbddec697ac302af7f1b5e93a885`
  - Windows PE x64 原生库（从 `v1.3.0` 经 `SHA256SUMS` 校验提取复用，4/4 逐字节一致）：
    - `wgpu_native.dll`（`12,048,384 B`）：`040a1574d783660553cbee575bd809bb72edadf6d9411dc78aa705ed60affba9`
    - `icicle_desktop.dll`（`2,633,216 B`）：`f0cc560ed5b9d0df2c82fb04f48ec0abcabe24e69a549d1cbc25bb03f69b521c`
    - `icicle_text.dll`（`2,306,560 B`）：`a3dac06def7d54004cbe74f0001dc447c3b31f11a83d1dda85b9b160c4f26679`
    - `icicle_jolt.dll`（`2,016,768 B`）：`df3123ade0a79d4d5f8514d9c76177cc547527835b073ccc4dc3f552fe36ab3f`
  - `.wasm` 最小导入表（与 `v1.3.0` 逐字节一致）：
    - `icicle-jolt.wasm`（2 imports）：`f277a89101c911d6c221ca23ceef0bf3dd72f6b1e2d54b590d52e33a472fa826`
    - `icicle-text.wasm`（7 imports）：`28de60c8f828f7589e158cc5a6a1207bc64d3a30f4c120df10c4485c8491e270`
- [x] **4. 供应链完整性与 SBOM 已产出**：
  - `.github/workflows/ci.yml` 4/4 外部 Action 锁定完整 40 位 commit SHA 且 `persist-credentials: false`；6 个原生上游 40 位 SHA 与双端构建脚本完全一致。
  - `fonts.json` 4/4 内置字体 SHA-256 校验通过；零第三方运行时 NuGet（`Directory.Packages.props` 零变更）。
  - 双端发行包 `LICENSES/` 均完整包含全部 11 份第三方许可证文件。
  - CycloneDX 1.5 JSON SBOM（`icicle-1.4.0-sbom.cdx.json`）随 GitHub Release 发布。
- [x] **5. 产物校验已生成**：
  - `SHA256SUMS` 覆盖全部 3 个发行产物并经 `sha256sum -c` 验证通过：
    - `icicle-editor-1.4.0-linux-x64.tar.xz`：`18ba33c9650cee6050215360718e2f5d5ded37cc4733e470afbfe3b27184a453`
    - `icicle-editor-1.4.0-win-x64.zip`：`079a0ffba2061795c1e162f59ea84e3698cafa087538956dd6b3059b18d5158f`
    - `icicle-1.4.0-sbom.cdx.json`：`61ebef9b65d3504122425cac8aa6f19a3522dde29212d7f787c50c96f2ddd1a7`

## 限时豁免（沿用 `v1.2.1` / `v1.3.0` 已批准条目，到期日：`2027-01-04` UTC）

| 漏洞 ID | 组件与版本 | 级别 / 类型 | 无补丁或不可达证据 | 缓解措施 | 到期日 (<=30d) | 签字 |
| --- | --- | --- | --- | --- | --- | --- |
| `pin-project-lite#100` (yanked) | `pin-project-lite 0.2.17`（经 `wgpu-native@6aed5095` 传递依赖） | Warning / `yanked` | 上游 `wgpu-native` `Cargo.lock` 锁定，待升级重锁 | 引擎不暴露 Rust 异步宏接口，仅通过受控 C ABI 调用渲染后端 | `2027-01-04` | `the-loki` |
| `RUSTSEC-2024-0436` | `paste 1.0.15`（`wgpu-native@6aed5095` 编译期 proc-macro） | Warning / `unmaintained` | 上游尚无替代修复版本（纯编译期宏，无运行期代码） | 仅构建期展开，无运行期攻击面 | `2027-01-04` | `the-loki` |

## 结论

- **判定**: `APPROVED`（附上述 2 条到期日 `2027-01-04` UTC 的 30 天限时豁免）
- **备注**: 本次审查严格按 §2.3 执行，仅修复已确认安全缺陷，未借审查改动业务逻辑。
