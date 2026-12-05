# 引擎发布安全审查规则（Engine Release Policy）

本文件是 `icicle-engine` 每次 **Engine Release**（打 `v*` tag 与发布 GitHub Release）的唯一安全审查事实来源。所有发版操作者（维护者与 AI Agent）在产出或公开任何引擎发行包前，**必须**逐项完成本规则要求的审查并保留证据；任一硬阻断项未通过，**严禁**打 tag、上传产物或发布 Release。

---

## 1. 适用范围与术语

- **覆盖范围**：每次 **Engine Release**，包含：
  1. 源码 tag（`vX.Y.Z`）与源码归档；
  2. 跨平台预编译发行包（如 `icicle-editor-<ver>-linux-x64.tar.xz`、`icicle-editor-<ver>-win-x64.zip` 及后续新增平台包）；
  3. 随包分发的原生共享库（`libwgpu_native`、`libicicle_desktop`、`libicicle_text`、`libicicle_jolt` / 对应 `.dll`、`.dylib`）、入库 WASM（`icicle-text.wasm`、`icicle-jolt.wasm`）、内置字体与 `LICENSES/`。
- **不在本规则范围（Out of scope）**：用户通过 `icicle publish --target desktop|web` 打包游戏项目的流程。
- **术语区分**：本规则中的 **Engine Release** 指引擎版本对外分发；[GLOSSARY.md](../GLOSSARY.md) 中既有的 **Release** 专指显式放弃一个 Asset 的数据，二者不得混用。

---

## 2. 安全红线、阻断级别与豁免口径

### 2.1 不可豁免硬阻断（零容忍）

出现以下任意一项时，**一律硬阻断且不得豁免**：

1. **未登记外联或遥测**：任何未经 §3.2 白名单登记的出站网络请求、埋点/分析 SDK、静默更新检查、崩溃自动上报或设备指纹采集。
2. **后门与恶意逻辑**：隐藏开关/调试后门、硬编码凭证或私钥、未授权远程代码执行、命令注入、`eval()`/`new Function()`、可疑混淆载荷、隐蔽持久化或反向连接。
3. **隐蔽字符攻击（Trojan Source）**：源码中出现非预期的 Unicode 双向控制字符或零宽字符（`U+061C`、`U+202A`–`U+202E`、`U+2066`–`U+2069`、`U+200B`/`U+200E`/`U+200F`、非测试目录的 `U+200C`/`U+200D` 及非文件头 `U+FEFF`）。
4. **未授权依赖或边界突破**：违反零第三方运行时 NuGet 红线、绕过 `IcicleEngine/Directory.Packages.props` 集中白名单，或在 `IcicleEngine/Native/` 下新增未经批准的原生子系统。
5. **供应链 pin 或哈希漂移**：原生上游未使用完整 40 位 commit SHA 锁定、实际拉取 commit 与锁定值不符、或入库 `.wasm`/字体无法对应到受审构建来源与哈希。
6. **密钥泄露与权限异常**：仓库/diff/产物中出现真实 Token、私钥、证书密码，或 CI workflow 出现非最小权限提升。
7. **基础门禁失败**：`NuGetAudit`（`NU1901`–`NU1904`）报错、Release/AOT/Trim 构建出现警告或错误、`Icicle.Architecture.Tests` 或全量 12 套件测试未全绿。

### 2.2 漏洞（CVE / Advisory）阻断与限时豁免

- **默认策略**：**Low 及以上**全部 CVE / 安全公告均阻断发布（NuGet 已通过 `IcicleEngine/Directory.Build.props` 的 `NuGetAuditLevel=low` + `NU1901`–`NU1904` 报错强制执行）。
- **唯一豁免通道**：仅允许针对**上游 C/C++/Rust 传递依赖**中满足以下任一条件的条目申请限时豁免：
  - 上游尚无可用修复版本；或
  - 经代码路径核验证明受影响功能在本引擎中**不可达**（且未编入或未暴露接口）。
- **禁止豁免**：任何 **Critical** 级可利用漏洞、已被公开主动利用（如 CISA KEV）的漏洞、以及 §2.1 所列全部红线项均**禁止豁免**。
- **豁免条件**：每条豁免必须在当次审查报告中记录漏洞 ID、受影响组件与版本、级别/CVSS、无补丁或不可达证据、缓解措施、**到期日（不超过 30 天）**与维护者签字。到期未修复则自动阻断下一次 Engine Release。

### 2.3 安全审查修复边界（禁止借审查改动业务逻辑）

- **仅修复已确认的安全问题**：发布安全审查后的代码改动**必须严格限定**于修复已确认的安全漏洞、越界/溢出/符号链接/验签等边界缺陷或 §2.1 供应链红线项。
- **禁止影响业务逻辑**：**严禁**借安全审查之名做特殊改动、重构、新增隐式回退/降级/兼容别名，或擅自改变既有业务行为与外部契约。
- **非安全改进延后单列**：审查过程中顺带发现的风格、性能或功能改进建议，仅可在审查记录备注或另开独立 Issue 讨论，经维护者明确决策后再单独实施，不得混入当次发版安全修复提交。

---

## 3. 强制审查清单与执行命令

每次发版前须在**干净工作树**与**禁用工具链遥测**环境下执行以下 5 项审查：

```bash
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
# 原生依赖已预拉取时启用离线构建，阻断编译期意外外联
# export CARGO_NET_OFFLINE=true
```

### 3.1 源码安全、边界与后门审查（`prev-tag..HEAD` 全量 Diff）

- [ ] **全量 Diff 独立复核**：对上一发行 tag 至候选 commit（`git log <prev-tag>..HEAD --stat` / `git diff <prev-tag>..HEAD`）完成独立人工审查（可辅以 AI 审查，但不可替代维护者签核），**禁止只扫网络入口**，必须同时覆盖以下 4 个审查面：
  1. **构建、补丁与源生成器**：`IcicleEngine/Native/`（C/C++、`wgpu-native.patch` 逐块核查、`sha256.h` 等密码学常量核对标准值、`CMakeLists.txt`）、`IcicleEngine/Scripts/`、`.github/workflows/`、`Directory.*.props`、`global.json`、各 `*.csproj`、`Icicle.Generators`（确认纯内存语法树生成，零文件/网络/进程 I/O）。
  2. **本地服务、MCP、CLI 与路径边界**：`RootFs`（防符号链接逃逸与 TOCTOU）、`InspectionTransport.cs` / `LocalInspectionHttp.cs`（仅绑定 `127.0.0.1`、鉴权 Bearer Token 与 `0600` 权限、`Content-Type: application/json`、同端口 `Origin`、并发与超时上限）、`EndpointFileHandle.cs`（经 `RootFs` 读取、仅限 `http://` + loopback、`AllowAutoRedirect = false`）、`McpServer.cs`（`--read-only` 必须 Fail-Closed、`appId` 白名单）、`PreviewServer.cs`（安全头与 `Host` 校验）、`Publish.cs`（`ValidateBundleName` 白名单 + `.csproj` MSBuild 元字符 `%`/`$`/`@`/`;`/`(`/`)` 转义 + 禁止 DTD/XXE 的多项目引用解析 + 拷贝跳过 symlink + 安全回滚 + Web 强制全量 AOT 拒绝 `split` + `--pub-key` 钉扎基础包 64 字节包头 SHA-256）、`Patch.cs`（离线增量 `.icpak` 构建、`0600` 私钥落盘、拒绝符号链接含悬空链接、禁止覆写基线包、严格要求 64 位构建时间戳递增）、`ContentPack.cs` / `ContentPackStore.cs`（64 字节小端包头与正 64 位 `Int64` 构建时间戳、包头与 TOC 时间戳一致校验、`flags == 0`、TOC SHA-256 与切片偏移/长度防溢出验界、重复时间戳 fail-closed、读取时完整 64 位 SHA-256 常时间比对、ECDSA NIST P-256 `.icpak.sig` 64 字节包头验签与 `BasePackHeaderSha256` 钉扎，校验失败直接报错不自动降级）、`SplitGameLoader.cs`（`PureIlInspector` 强制纯 IL + iOS/`--no-jit` 运行期无 JIT 守卫 + 仅内存流加载）、`ProjectTools.cs`、`RoslynGameLoader.cs`（`PublishAot=true` 剔除）。
  3. **不可信资产解码器与语法解析器（纯 C#）**：`ContentPack`、`BakedMesh`、`BakedTexture`、`PngCodec`、`JpegCodec`、`GltfImporter`/`GltfDocument`、`TomlCodec`、`WeslParser`/`WeslLinker`、`Audio` 头解析、`SfntInspector`、`SceneCodec`、`AssetIdScanner`、`JsonSchemaValidator`——确认先验界再分配（`checked`/`long`）、拒绝负长度/负偏移、具备像素/大小/解压预算、显式递归深度上限（防不可捕获 `StackOverflowException`）及正则 `matchTimeout`。
  4. **GPU 着色器、浏览器桥与原生 FFI 边界**：禁止对外部/不可信 WGSL 无条件调用 `wgpuDeviceCreateShaderModuleTrusted(..., ShaderRuntimeChecksNone)`；浏览器 `icicle-browser.js` / `worker.js` 核查 `postMessage` 与 `dotnetUrl` 同源、WASM scratch 上限 `<= 0x7fff_ffff`（防 `ToUint32` 截断）、命令回放拒绝负长度；原生侧核查 Windows `LoadLibraryEx(..., LOAD_LIBRARY_SEARCH_*)`、超分库先匹配 GPU 且校验权限与 SHA-256、Release 禁用向上遍历父目录找库、`icicle_desktop_set_env` 变量名白名单、自定义分配器 `SIZE_MAX` 溢出、音频 PCM 解压上限及同世界并发锁。
- [ ] **禁止危险模式与构建钩子**：确认无 `UseShellExecute = true`、无字符串拼接 shell 命令、无 `eval()` / `new Function()`、无 `[DllImport]`、无反射 `JsonSerializer`、无自定义 MSBuild 执行钩子、无非预期 `.git/hooks/`：

```bash
git grep -niE '<Exec\b|<UsingTask\b|<PreBuildEvent|<PostBuildEvent|<Import\s+Project="http' \
  -- 'IcicleEngine/**/*.csproj' 'IcicleEngine/*.props' || echo "OK: 0 MSBuild hooks"
find .git/hooks -maxdepth 1 -type f ! -name '*.sample'
```
- [ ] **Trojan Source / 隐蔽 Unicode 扫描（期望 0 命中）**：

```bash
python3 - <<'PY'
import subprocess, sys
bad = set(list(range(0x202A, 0x202F)) + list(range(0x2066, 0x206A)) + [0x061C, 0x200B, 0x200E, 0x200F])
zwj = {0x200C, 0x200D}
hits = []
for fb in subprocess.check_output(["git", "ls-files", "-z"]).split(b"\0"):
    if not fb:
        continue
    path = fb.decode("utf-8", "replace")
    try:
        data = open(path, "rb").read().decode("utf-8")
    except Exception:
        continue
    for lineno, line in enumerate(data.splitlines(), 1):
        for col, ch in enumerate(line, 1):
            cp = ord(ch)
            if (
                cp in bad
                or (cp in zwj and not path.startswith("IcicleEngine/Tests/"))
                or (cp == 0xFEFF and not (lineno == 1 and col == 1))
            ):
                hits.append(f"{path}:{lineno}:{col} U+{cp:04X}")
if hits:
    print("\n".join(hits))
    sys.exit(1)
print("OK: 0 hidden/bidi control characters")
PY
```

- [ ] **密钥与硬编码凭证扫描**：使用 `gitleaks git --log-opts="<prev-tag>..HEAD"`（或等价离线扫描器）确认 0 泄露。
- [ ] **基础架构、AOT 与全量测试门禁**：

```bash
dotnet build IcicleEngine/IcicleEngine.slnx -c Release
dotnet build IcicleEngine/Src/Icicle.WebRunner -c Release
dotnet build IcicleEngine/Src/Icicle.Host.Native -c Release -p:PublishAot=true \
  -p:UseArtifactsOutput=true -p:ArtifactsPath=/tmp/icicle-aot-check
ICICLE_CHECK_BOUNDARIES=1 dotnet test IcicleEngine/IcicleEngine.slnx -v minimal
```

### 3.2 零遥测与敏感能力白名单核验

引擎运行时默认**零遥测、零静默外联**。所有网络、子进程与动态加载调用点必须位于下表受审白名单内；**新增任何调用点必须先更新本表并在发版记录中说明用途与安全边界**。

#### 受审基线能力白名单

| 类别 | 文件 | 能力 / API | 合法用途与安全边界 |
| --- | --- | --- | --- |
| 本地 HTTP/RPC | `IcicleEngine/Src/Icicle.Host.Native/InspectionTransport.cs` | `HttpListener`、`TcpListener`、`HttpClient` / `SocketsHttpHandler` | 仅默认绑定 `127.0.0.1` 的 JSON-RPC 2.0 检视服务与显式目标 URL RPC 客户端（不主动连接外部域名） |
| 本地 HTTP 适配 | `IcicleEngine/Src/Icicle.IO/LocalInspectionHttp.cs` | `HttpListenerContext` | 配合 `InspectionTransport` 处理本地检视请求 |
| 本地预览服务 | `IcicleEngine/Src/Icicle.Cli/PreviewServer.cs` | `HttpListener`、`TcpListener` | `icicle preview` 静态 Web 产物本地预览（COOP/COEP 头，显式命令启动） |
| RPC 客户端注入 | `IcicleEngine/Src/Icicle.Cli/CliApp.cs`、`DefaultEditorCommandRunner.cs`、`Icicle.Mcp/McpServer.cs` | 可选 `HttpClient` 参数 | 透传用户/测试指定的本地 RPC 连接，不内置外部地址 |
| 浏览器资源/WASM/Relay | `IcicleEngine/Src/Icicle.Host.Browser/wwwroot/icicle-browser.js`、`BrowserRelayClient.cs` | `fetch()`、`WebSocket` | 加载同源烘焙资产与按需 `.wasm` 模块；`WebSocket` 仅在开发/预览显式配置 Relay URL 时连接 |
| 构建与工具子进程 | `IcicleEngine/Src/Icicle.Cli/Publish.cs` | `Process.Start` | `icicle publish` / `icicle patch` 调用本机 `.NET` 工具链构建发布与纯 IL 补丁产物 |
| 外部工具启动 | `IcicleEngine/Src/Icicle.Host.Native/ProjectTools.cs` | `Process.Start`（`UseShellExecute = false`、`ArgumentList`） | 用户显式触发的外部工具/编辑器命令 |
| 系统字体回退 | `IcicleEngine/Src/Icicle.Host.Desktop/SystemFontFallback.cs` | `Process.Start("fc-match")`（`UseShellExecute = false`、`ArgumentList`） | Linux 按码点查询本机已安装回退字体路径 |
| 受控动态库加载 | `IcicleEngine/Native/NativeLibSearch.cs`、`Icicle.WebGpu.Native/NativeBindings.cs`、`Icicle.Physics.Jolt/NativeJoltBridge.cs` | `NativeLibrary.TryLoad` | 仅加载 4 个受控引擎原生库 |
| 显卡超分/Vulkan 探测 | `IcicleEngine/Native/Desktop/Src/dynlib.h`（供 `vulkan_probe.cpp`、`upscaler_{directsr,dlss,fsr,xess}.cpp` 使用） | `dlopen` / `LoadLibraryExA`（禁 CWD） | 仅探测本机 Vulkan（系统目录）与经 SHA-256 校验的厂商超分 SDK 运行时库 |
| 开发期热重载 | `IcicleEngine/Src/Icicle.Host.Native/RoslynGameLoader.cs` | 可回收 `AssemblyLoadContext` | 仅开发期 C# 脚本热重载（`PublishAot=true` 下已排除） |
| 分离模式客户程序集加载 | `IcicleEngine/Src/Icicle.Host.Native/SplitGameLoader.cs` | 可回收 `AssemblyLoadContext.LoadFromStream` | 仅桌面 `split` 宿主使用；仅从内存流加载经 `PureIlInspector`（`ILOnly` 且无 R2R 头）、SHA-256 及可选 ECDSA P-256 验签的纯 IL 客户程序集，含 iOS/`--no-jit` 运行期守卫；不内置任何外联下载器 |

- [ ] **宿主构建遥测状态核查**：确认发版机已持久化设置 `DOTNET_CLI_TELEMETRY_OPTOUT=1`（检查 `echo "${DOTNET_CLI_TELEMETRY_OPTOUT:-<unset>}"` 与 `~/.dotnet/TelemetryStorageService`）。
- [ ] **源码能力与遥测 API 扫描（逐条对照上表，未登记项必须阻断）**：

```bash
git grep -niE 'HttpClient|HttpListener|TcpListener|TcpClient|UdpClient|SocketsHttpHandler|new Socket\(|ClientWebSocket|new WebSocket\(|navigator\.sendBeacon|XMLHttpRequest|\bfetch\(|telemetry|analytics|\bsentry\b|appinsights|mixpanel|posthog|DiagnosticSource|ActivitySource|System\.Diagnostics\.Metrics|\bEventSource\b' \
  -- IcicleEngine/Src/ IcicleEngine/Native/

git grep -nE 'Process\.Start|NativeLibrary\.(Try)?Load|Assembly\.Load|AssemblyLoadContext|dlopen|LoadLibrary|system\(|popen\(|eval\(|new Function\(|UseShellExecute\s*=\s*true|ShaderRuntimeChecksNone' \
  -- IcicleEngine/Src/ IcicleEngine/Native/
```

- [ ] **发行产物、ELF/PE 加固与 WASM 导入表核验**：对打出的每个预编译二进制、共享库、`.wasm` 与 JS 产物抽检意外 URL / 遥测关键词、动态库依赖、编译期加固标志（Full RELRO `BIND_NOW`、不可执行栈 `GNU_STACK RW`、无 `RPATH`/`RUNPATH`、符号隐藏）与 WASM 最小导入表（无网络/文件打开/进程执行导入）：

```bash
# 示例：检查发行包内非许可证文本中的外网 URL（按平台替换产物路径）
strings <release-binary-or-lib> | grep -iE 'https?://|wss?://|telemetry|analytics|\bsentry\b|dc\.services\.visualstudio|vortex\.data\.microsoft' | sort -u
# Linux 动态库导入、RELRO / NX / RPATH 与导出符号数量核验
for f in IcicleEngine/Native/Build/*.so; do
  relro=$(readelf -lW "$f" | grep -q GNU_RELRO && echo RELRO || echo NO_RELRO)
  bind=$(readelf -dW "$f" | grep -qE '\bBIND_NOW\b|\(FLAGS\).*\bNOW\b' && echo FULL || echo PARTIAL)
  stack=$(readelf -lW "$f" | awk '/GNU_STACK/{print $7}')
  rpath=$(readelf -dW "$f" | grep -cE '\((RPATH|RUNPATH)\)' || true)
  syms=$(nm -D --defined-only "$f" | wc -l)
  echo "$(basename "$f"): $relro/$bind stack=$stack rpath=$rpath syms=$syms"
done
ldd <release-binary-or-so>
# 核查 .wasm 仅含最小受审导入（零网络/文件系统/执行导入）
python3 - <<'PY'
import pathlib
def read_u32(b, i):
    r = s = 0
    while True:
        x = b[i]; i += 1
        r |= (x & 0x7f) << s
        if not (x & 0x80): return r, i
        s += 7
for p in sorted(pathlib.Path("IcicleEngine/Native/Wasm").glob("*.wasm")):
    b = p.read_bytes(); i = 8; imports = []
    while i < len(b):
        sid = b[i]; i += 1; slen, i = read_u32(b, i); end = i + slen
        if sid == 2:
            cnt, i = read_u32(b, i)
            for _ in range(cnt):
                ml, i = read_u32(b, i); mod = b[i:i+ml].decode("utf-8", "replace"); i += ml
                nl, i = read_u32(b, i); name = b[i:i+nl].decode("utf-8", "replace"); i += nl
                kind = b[i]; i += 1
                if kind == 0: _, i = read_u32(b, i)
                elif kind == 1: i += 1; fl, i = read_u32(b, i); _, i = read_u32(b, i); (_, i) = read_u32(b, i) if (fl & 1) else (0, i)
                elif kind == 2: fl, i = read_u32(b, i); _, i = read_u32(b, i); (_, i) = read_u32(b, i) if (fl & 1) else (0, i)
                elif kind == 3: i += 2
                imports.append(f"{mod}.{name}")
        i = end
    print(f"{p.name}: {len(imports)} imports -> {imports}")
PY
```

### 3.3 漏洞扫描（NuGet + 原生 C/C++/Rust）

扫描工具**仅作为 CI 或离线审计工具运行**，严禁进入引擎运行时依赖树。

- [ ] **NuGet 依赖（含传递依赖，期望 0 漏洞）**：

```bash
dotnet restore IcicleEngine/IcicleEngine.slnx
dotnet list IcicleEngine/IcicleEngine.slnx package --vulnerable --include-transitive
```

- [ ] **Rust 传递依赖（`wgpu-native` `Cargo.lock`）**：拉取锁定 commit 的 `wgpu-native` 后，对其 `Cargo.lock` 运行：

```bash
cargo audit --file <wgpu-native-src>/Cargo.lock --deny warnings
# 或使用 osv-scanner --lockfile=<wgpu-native-src>/Cargo.lock
```

  - **告警处置口径**：因安全/soundness 原因被 **`yanked`** 的 crate 按 §2.2 漏洞口径处理（须升级或走 ≤ 30 天不可达豁免）；**`unmaintained`** 告警须记录评估并在无上游替代时登记限时豁免。

- [ ] **C/C++ 原生上游（`glfw`、`miniaudio`、`freetype`、`harfbuzz`、`JoltPhysics`）**：按 §3.4 锁定版本与 commit 核查 OSV / NVD / GHSA 安全公告，并逐行复核 `IcicleEngine/Native/WebGpu/wgpu-native.patch` 的新增修改。

### 3.4 供应链完整性与构建环境

#### 四类供应链资产基线

1. **NuGet 包**（`IcicleEngine/Directory.Packages.props`）：核心运行库保持 **0 第三方运行时依赖**；当前仅允许开发期 `Microsoft.CodeAnalysis.CSharp`（`PublishAot=true` 排除）及 3 个测试包（`Microsoft.NET.Test.Sdk`、`xunit`、`xunit.runner.visualstudio`）。每次升版须核验发布者签名/来源、许可证与变更日志。
2. **6 个原生上游（必须以完整 40 位 commit SHA 锁定）**：

| 上游 | 仓库 URL | 锁定文件 | 当前版本 / Commit SHA |
| --- | --- | --- | --- |
| `wgpu-native` | `https://github.com/gfx-rs/wgpu-native.git` | `IcicleEngine/Native/WebGpu/CMakeLists.txt` | `6aed50955d934ac36049ba8d002034841633ae02`（+ `wgpu-native.patch`） |
| `glfw` | `https://github.com/glfw/glfw.git` | `IcicleEngine/Native/Desktop/CMakeLists.txt` | `7b6aead9fb88b3623e3b3725ebb42670cbe4c579` |
| `miniaudio` | `https://github.com/mackron/miniaudio.git` | `IcicleEngine/Native/Desktop/CMakeLists.txt` | `877ea4a7c2601c7b0f2a44e83dfac42e6470fea6` |
| `freetype` | `https://gitlab.freedesktop.org/freetype/freetype.git` | `IcicleEngine/Native/Text/CMakeLists.txt`、`IcicleEngine/Scripts/BuildTextWasm.sh` | `VER-2-15-0` / `37515cf56ba3349656049edbed89ffc6f6466f2d` |
| `harfbuzz` | `https://github.com/harfbuzz/harfbuzz.git` | `IcicleEngine/Native/Text/CMakeLists.txt`、`IcicleEngine/Scripts/BuildTextWasm.sh` | `15.1.0` / `3df40d9b98d6b32f0e4288d4ecfbb158ddb3a372` |
| `JoltPhysics` | `https://github.com/jrouwe/JoltPhysics.git` | `IcicleEngine/Native/Jolt/CMakeLists.txt`、`IcicleEngine/Scripts/BuildJoltWasm.sh` | `v5.7.0` / `cf16769bb0ede9c45d57d06068ff0689e9702f5c` |

- [ ] 核对原生双端脚本（`CMakeLists.txt` 与 `Build*Wasm.sh`）的 tag 与 40 位 SHA 完全一致，无浮动分支/tag；复用缓存的原生 git 目录时，**必须同时校验 `git status --porcelain` 为空**（防本地脏改动绕过 `HEAD == SHA`）。
- [ ] **入库预编译二进制、着色器字节码与字体**：
  - `IcicleEngine/Native/Wasm/icicle-text.wasm`、`IcicleEngine/Native/Wasm/icicle-jolt.wasm`：若距上一 tag 有变更（或执行年度复核），须使用固定版本 Emscripten 与 `BuildTextWasm.sh` / `BuildJoltWasm.sh` 从锁定源码洁净重建，核对输出 SHA-256 与入库文件一致并记录构建工具版本。
  - `IcicleEngine/Native/Desktop/Src/upscale_spirv.h`：预编译 SPIR-V 字节码头文件（魔数 `0x07230203`；原注释引用的 `scripts/gen-upscale-spirv.py` 已不在仓内），如有任何变更必须提供对应源码与反汇编/重建验证。
  - `IcicleEngine/Src/Icicle.Text.Fonts/Fonts/`（`Inter.ttf`、`JetBrainsMono.ttf`、`NotoSansSC-GB2312.ttf`、`icicle-icons.ttf`、`fonts.json`）：确认无未经登记的新增二进制文件，逐字节校验与 `fonts.json` 的 `sha256`/`bytes` 一致。
  - 核查 `Directory.Packages.props` 无多余未引用包，且仓库根与工作树无意外残留二进制/安装包。
  - 快速核查命令：

```bash
git ls-files 'IcicleEngine/**/*.wasm' 'IcicleEngine/**/*.ttf' 'IcicleEngine/**/*.dll' \
  'IcicleEngine/**/*.so' 'IcicleEngine/**/*.dylib' 'IcicleEngine/**/*.exe'
python3 - <<'PY'
import json, hashlib, pathlib, sys
d = pathlib.Path("IcicleEngine/Src/Icicle.Text.Fonts/Fonts")
ok = True
for f in json.loads((d / "fonts.json").read_text())["fonts"]:
    raw = (d / f["file"]).read_bytes()
    h = hashlib.sha256(raw).hexdigest()
    if len(raw) != f["bytes"] or h != f["sha256"]:
        print(f"MISMATCH: {f['file']} bytes={len(raw)} sha256={h}")
        ok = False
if not ok: sys.exit(1)
print("OK: all bundled fonts match fonts.json")
PY
sha256sum IcicleEngine/Native/Wasm/*.wasm
```

- [ ] **构建工具链与 CI Actions**：
  - 核对 `IcicleEngine/global.json` 中的 `.NET` SDK 版本与实际构建机版本一致。
  - 核对 `.github/workflows/*.yml` 中所有外部 Action 已固定到**完整 40 位 commit SHA**（非 `@v4`/`@stable` 等浮动引用），`actions/checkout` 配置 `persist-credentials: false`，且顶层 `permissions: contents: read`，仅发布作业授予最小必要写权限。
- [ ] **第三方许可证随包完整**：确认发行包 `LICENSES/` 完整包含 `Native/{Desktop,Jolt,Text}/Licenses/` 与 `Native/WebGpu/LICENSE.wgpu-native-*`。

### 3.5 产物校验、SBOM 与构建溯源

每个 Engine Release 必须随发行包一起生成并发布以下产物：

- [ ] **`SHA256SUMS`**：覆盖全部发行压缩包与 SBOM（`sha256sum <artifacts...> > SHA256SUMS`）。
- [ ] **SBOM**：生成 CycloneDX 或 SPDX JSON（如 `syft` / `cyclonedx` + 列出 6 个原生上游精确 commit、Rust `Cargo.lock` crates、NuGet 包、`.wasm` 与内置字体哈希）。
- [ ] **签名与构建溯源**：对发行包与 `SHA256SUMS` 生成加密签名（GPG 或 Sigstore `cosign`）和/或 GitHub Artifact Attestation（`actions/attest-build-provenance` / `gh attestation verify`）。

---

## 4. 每次发版必交的 5 类证据与签核模板

未集齐全部 5 类证据的发版视为未通过审查：

1. **签核版安全审查记录**（含 `prev-tag..HEAD` 源码/后门/Unicode/权限 diff 复核结论）；
2. **漏洞扫描零阻断报告**（NuGet + `cargo-audit` + 5 个 C/C++ 原生上游公告核查）；
3. **源码与产物零遥测/外联核验记录**（对照 §3.2 白名单 + 产物 `strings`/`ldd` 抽检 + 遥测环境变量关闭确认）；
4. **供应链完整性记录与 SBOM**（CycloneDX/SPDX、原生 commit SHA 一致性、`.wasm` 重建核验、CI Actions pin 核验、`LICENSES/` 核验）；
5. **产物校验与溯源凭证**（`SHA256SUMS` + 签名 / Artifact Attestation 校验结果）。

> 可直接复制下方模板，附于当次 GitHub Release 发版工单评论或归档至 `docs/releases/audit-vX.Y.Z.md`：

```markdown
# Engine Release 安全审查记录：vX.Y.Z

- **候选 Commit**: `<40-char SHA>`
- **对比基线 Tag**: `vA.B.C`（`<prev-tag>..HEAD`）
- **审查日期 (UTC)**: `YYYY-MM-DD`
- **构建环境**: OS / `.NET` SDK / Rust / CMake / Emscripten 版本；`DOTNET_CLI_TELEMETRY_OPTOUT=1` 已启用
- **审查人 / 签核人**: `<name>`（及独立复核人/AI 辅助记录）

## 必交证据勾选
- [ ] 1. 源码、边界与后门 Diff 复核完成（含 RPC/MCP/RootFs/Publish、纯 C# 解析器预算与递归、WGSL Naga 检查、浏览器桥与原生 FFI；Trojan Source `0`、MSBuild/`.git/hooks` `0`、密钥扫描 `0`、全量 Release/AOT/12 套件测试 0 警告全绿）
- [ ] 2. 漏洞扫描零阻断（NuGet `0` 漏洞、`wgpu-native` `cargo-audit` `0` 未处置漏洞/yanked/unmaintained、5 个 C/C++ 上游公告已核查）
- [ ] 3. 零遥测、外联与二进制加固核验通过（宿主 `DOTNET_CLI_TELEMETRY_OPTOUT=1`、源码能力全在 §3.2 白名单；产物 `strings`/`ldd`、ELF Full RELRO/NX/符号导出、`.wasm` 最小导入表均通过）
- [ ] 4. 供应链完整性与 SBOM 已产出（6 个原生上游 40 位 SHA 一致且缓存树洁净、`.wasm` 与 `upscale_spirv.h` 已核验、`fonts.json` 哈希一致、`LICENSES/` 完整、Actions 40 位 SHA + `persist-credentials: false` 已核验）
- [ ] 5. 产物校验与溯源已生成（`SHA256SUMS` + 签名 / Artifact Attestation 已验证）

## 限时豁免（仅限上游 C/C++/Rust 传递依赖 Low/Medium/High 无补丁或不可达条目；无则填“无”）
| 漏洞 ID | 组件与版本 | 级别 / CVSS | 无补丁或不可达证据 | 缓解措施 | 到期日 (≤30d) | 签字 |
| --- | --- | --- | --- | --- | --- | --- |
| 无 | - | - | - | - | - | - |

## 结论
- **判定**: `APPROVED` / `BLOCKED`
- **备注**: <异常说明或白名单变更引用>
```

---

## 5. 当前已知缺口与后续自动化目标

以下项目为当前仓库尚未自动化的部分；在自动化落地前，发版时须按 §3 手动执行并记录结果（不属本次纯文档规则改动范围）：

1. `.github/workflows/ci.yml` 中 4 个外部 Action 已固定为完整 40 位 commit SHA 且 `actions/checkout` 已启用 `persist-credentials: false`（后续新增 workflow/Action 须保持同等锁定）。
2. 尚未启用 NuGet 锁文件（`RestorePackagesWithLockFile=true` + `packages.lock.json` + `--locked-mode`）。
3. 尚无独立的 `.github/workflows/release.yml` 硬阻断发版流水线（自动运行 `cargo-audit` / `osv-scanner` / `gitleaks` / SBOM / `attest-build-provenance`）。
4. 尚无单入口本地发布审计脚本（`IcicleEngine/Scripts/`）及 `Icicle.Architecture.Tests` 中的敏感能力白名单静态断言测试。
