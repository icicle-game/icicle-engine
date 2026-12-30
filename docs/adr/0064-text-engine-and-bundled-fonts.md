# 文字由一个 WASM 的 Text Engine（FreeType + HarfBuzz）排版与光栅化，桌面、无头与浏览器共用同一份；Inter、JetBrains Mono 与 Noto Sans SC 子集随引擎入库

> **Note:** 桌面与无头改用同源的原生库 `libicicle_text`（[ADR-0076](0076-dotnet11-dual-target-migration.md)），只有浏览器用 `icicle-text.wasm`，由 `BuildTextWasm.sh` 以 Emscripten 编译。字体子集脚本已不在仓库。

现状有三条路，各出各的字：桌面 Editor 用原生插件里的 FreeType，字体来自写死的 Debian/Ubuntu 系统路径（本机命中的是 Noto Sans 而不是 Inter）；`nodeHost` 没有光栅器，无头截图只有 5×7 位图和"豆腐块"；浏览器走 Canvas2D。三条路都按码点逐字累加取整后的 advance，没有字距，没有 shaping，也没有亚像素定位。重设计要求截图就是真实观感，所以文字只留一份实现。

**一份实现，三个宿主。** 新包 `packages/text`（`@icicle-engine/text`）带一个用 wasi-sdk 编译的 WebAssembly 模块 `icicle-text.wasm`，里面是 FreeType 2.15.0（光栅化）和 HarfBuzz 15.1.0（shaping），外加一层很薄的 C 接口。桌面 Editor、无头 Node 和浏览器（包括 Worker）加载的是同一份二进制和同一批字体字节，所以同一段文字在三处得到逐字节相同的字形位图和相同的度量。原生插件里的 FreeType 和 `font_rasterizer.cpp` 删除；`Host.rasterizeGlyph`、`HostGlyphRasterizer`、`HostRasterizedGlyph`、`HostFontFamily`、`HostFontWeight` 也从 `core` 删除，Host 不再参与光栅化。加载一次的结果叫 Text Engine，每个 JS realm 一个：`loadTextEngine()` 返回一个记忆化的 Promise。桌面进程里 `main`、`play`、`editor` 三个 App 共用它，字体字节只拷进 WASM 内存一次。`UiPlugin.start` 会 `await` 它。

**入库的字体（Bundled Font）。** 三个文件都取自 `google/fonts` 的固定提交 `5026800714d07231937d92eb4cceabf06e05d74e`，许可都是 SIL OFL 1.1：

| 文件（`packages/text/fonts/`） | 来源 | 版本 | 处理 | 体积 | 轴 |
|---|---|---|---|---|---|
| `Inter.ttf` | `ofl/inter/Inter[opsz,wght].ttf`，sha256 `29160a80…dc559031` | 4.001 | 原样 | 876,576 B | opsz 14–32，wght 100–900，默认 400 |
| `JetBrainsMono.ttf` | `ofl/jetbrainsmono/JetBrainsMono[wght].ttf`，sha256 `48715a42…193ffeda` | 2.211 | 原样 | 187,208 B | wght 100–800，默认 400 |
| `NotoSansSC-GB2312.ttf` | `ofl/notosanssc/NotoSansSC[wght].ttf`，sha256 `a3041811…199af0da` | 2.004 | 先按字符子集化，再把 wght 限到 400–600 | 4,067,332 B | wght 400–600，**默认 400** |

- **CJK 子集的范围**：GB2312 的全部 7445 个码位（6763 个汉字，加上它自带的全角标点、假名、希腊与西里尔字母、制表符），再加 U+3000–303F 与 U+FF00–FFEF，共 7631 个码点、8362 个字形。拉丁字母与通用标点不进这个子集，它们由 Inter 负责。
- **默认字重**：原文件的 wght 默认值是 100（Thin）。限轴以后默认值落到 400，所以不设轴坐标时也不会画成细体。
- **命名**：OFL 的保留字体名只有 "Source"，子集保留原来的 name 表（家族名 "Noto Sans SC"），不改名。
- **许可文件**：`packages/text/LICENSES/` 放 `OFL-1.1-Inter.txt`、`OFL-1.1-JetBrainsMono.txt`、`OFL-1.1-NotoSansSC.txt`（各自原样复制）、`FTL.txt`、`HarfBuzz-MIT.txt`。`packages/text/NOTICE` 写 FTL 要求的致谢行。
- **清单**：`packages/text/fonts/fonts.json` 列出每个文件的家族、版本、来源 URL、sha256、轴范围和 hinting 方式。运行时按它加载，单元测试拿它核对文件哈希。
- **仓库体积**：三个字体共 5.13 MB，压缩后约 3.0 MB；加上约 1.2 MB 的 wasm，仓库的 pack 从 17.3 MB 增加约 3.5 MB。不用 Git LFS：可移植 Editor 是用 `git archive` 打包的，LFS 文件在那里只会是指针，每个 agent worktree 也得各自拉一遍。
- **随包分发**：Bundled Engine 与可移植 Editor 本来就是 `packages/` 的源码，所以字体和 wasm 跟着走，不需要额外的打包步骤。

**子集化可复现。** 有两个脚本，都只在升级字体或依赖时手动运行，不进 `pnpm verify`。

- `packages/text/scripts/build-fonts.sh` 做四件事：
  1. 从上面的固定提交下载三个源文件，核对 sha256。
  2. Inter 和 JetBrains Mono 原样复制。
  3. 以 `SOURCE_DATE_EPOCH=0 uv run --no-project --with fonttools==4.68.0 python -I scripts/subset_cjk.py` 生成 CJK 子集。`subset_cjk.py` 用 Python 的 `gb2312` 编解码器枚举码位，再依次调用 `fontTools.subset`（`layout_features=["*"]`、`name_IDs=["*"]`、`name_languages=["*"]`、`notdef_outline=True`）和 `varLib.instancer`（`wght=(400, 600)`）。顺序是先子集、后限轴：反过来做，fontTools 4.68 会报错。
  4. 核对输出的 sha256：`e08d72c850de99066807547678660be49a522663b305a1964cfa30715be663e8`。这个值两次运行结果相同，已实测。
- `packages/text/scripts/build-wasm.sh` 做四件事：
  1. 下载 wasi-sdk-34（`wasi-sdk-34.0-x86_64-linux.tar.gz`，sha256 `b761e3a0…0984b2c4`）。
  2. 按 tag 浅克隆 FreeType `VER-2-15-0`（提交 `37515cf5…6466f2d`）和 HarfBuzz `15.1.0`（提交 `3df40d9b…ecfbb158`），并核对 HEAD。
  3. 用 `-Oz -mexec-model=reactor -fno-exceptions -fno-rtti` 编译 `packages/text/native/icicle_text.c`、HarfBuzz 的 `harfbuzz.cc`（`HB_NO_MT`）和 FreeType 的一组模块。FreeType 只启用 truetype、sfnt、cff、psaux、pshinter、psnames、autofit、smooth；cff 是给系统回退里的 OTF/OTC 用的。关闭 zlib、bzip2、png、brotli 和 FreeType 自带的 HarfBuzz 集成。
  4. 输出 `packages/text/wasm/icicle-text.wasm`，并打印它的 sha256。
- 构建产物入库。`itx_version()` 返回 `"freetype 2.15.0; harfbuzz 15.1.0"`，单元测试断言这个字符串，并断言 wasm 不超过 1.5 MB；超了先给 HarfBuzz 开 `HB_LEAN`。

**字族、回退与系统字体。** 样式里写的是字族 id，不是文件：

| 字族 | 回退链 | hinting | 默认 OpenType 特性 |
|---|---|---|---|
| `ui` | Inter → Noto Sans SC → 系统回退 | light | `tnum`，只作用在数字串上（ADR-0058："数字一律等宽数字"；见下文"数字"） |
| `mono` | JetBrains Mono → Noto Sans SC → 系统回退 | light | 无（`calt` 保持字体默认） |
| `icon` | ADR-0065 构建的 `icicle-icons.ttf`，放在 `packages/text/fonts/`，没有回退 | none，亚像素档位固定为 0，不经 shaping（码点经 `itx_glyph_for` 直接得到 glyph id） | 无 |

- **按脚本分段，按字簇回退**：先按 Unicode Script 把文字切成段，Common 与 Inherited 类字符并入前一段（在开头时并入后一段）。段的 Face 是回退链里第一个覆盖该段任一"强"字符的 Face。段内再按字素簇（`Intl.Segmenter`）取字：强字符簇取链里第一个覆盖整簇（Inherited 字符不计）的 Face，Common 字符簇先试段的 Face，它没有时才往后找；相邻同 Face 的字簇合成一个子段 shaping，字簇内部从不切开。所以 `“中文”` 的引号取 Noto 的全角字形，`Hello “world”` 的引号取 Inter 的；一段中文里只有 GB2312 以外的那个字换成系统回退字体，其余仍是 Noto Sans SC。`lang` 以 `zh` 开头时，`“”‘’…—·` 无论挨着什么都取 CJK Face，满足界面文案 ADR 对 zh-CN 标点的要求：`无法保存“main.scene”` 的引号是全宽的。所有 Face 都缺的字画成主 Face 的 `.notdef`，并记进缺字表。
- **系统回退是 Host 的可选能力**：`Host.fontFallback?: (codePoint: number) => Promise<Optional<HostFontFile>>`，其中 `HostFontFile = { bytes: Uint8Array; index: number; name: string; path: string }`。
  - 只有 Desktop Host 实现它。Linux 上调 `fc-match -f '%{file}\n%{index}' 'sans-serif:charset=<hex>'`；Windows 上依次试 `msyh.ttc`、`msjh.ttc`、`YuGothR.ttc`、`malgun.ttf`、`seguisym.ttf`；macOS 上依次试 `PingFang.ttc`、`Hiragino Sans GB.ttc`、`AppleSDGothicNeo.ttc`、`Apple Symbols.ttf`。
  - Text Engine 遇到第一次缺的码点时，本帧照画 `.notdef`，同时异步请求回退。回退返回后，把那个 Face 追加到所有字族的链尾，作废含 `.notdef` 的 shaping 与排版缓存，并把 UI 树标脏。
  - `nodeHost` 与浏览器 Host 不实现它：无头截图因此是确定的，浏览器也没有可移植的办法读系统字体文件。
  - 字体解析发生在 WASM 沙箱里。系统回退字体与 `registerFace` 的项目字体先在一次性实例里打开并光栅化一个字形，通过了才进共享实例。之后共享实例若在用某个回退或项目 Face 时 trap，Text Engine 就新建实例，按原顺序重新载入全部 Face 与 Face Instance（id 不变），把该 Face 移出所有回退链、文件列入本进程的黑名单，然后作废排版缓存、增加 revision 让 UI 重新排版。内置字体导致的 trap 照样重建实例，但错误会抛出。
- **其他 Face**：`TextEngine.registerFace(bytes, { family, hinting })` 是公开 API，Project 自带字体以后就从这里接入（怎么作为 Asset 加载另开票）。`UiPlugin` 配置 `bundledFonts?: readonly ("mono" | "cjk")[]`，默认两者都要；`ui` 总是加载。体积敏感的网页游戏可以去掉 CJK，没被引用的字体不会被下载。

**可变字体用轴坐标，不用命名实例。** 一个 Face Instance 对应（文件，wght，opsz），是 C 侧的一个独立 `FT_Face`（`FT_New_Memory_Face`，共享同一块字节）加一个 `hb_font`，两者设同一组坐标：

- FreeType 侧调 `FT_Set_Var_Design_Coordinates`，轴顺序取自 `FT_Get_MM_Var`。
- HarfBuzz 侧在同一字节的 `hb_face` 上调 `hb_font_set_variations`，用 hb-ot 自己的度量函数，不经 hb-ft。
- 坐标取值：wght 取样式的字重，钳到该文件的轴范围（Noto 子集是 400–600）；Inter 的 opsz 取 `clamp(round(逻辑字号), 14, 32)`，用逻辑字号而不是设备字号，因为光学尺寸描述的是阅读尺寸。

命名实例做不到连续的 opsz，也做不到不在实例表里的字重，所以不用。ADR-0060 的字号阶梯只产生这几种 Instance：`ui` 400/500/600 × opsz 14（11、12、13 px）与 opsz 15（15 px），`mono` 400，Noto 400/500/600。

**Shaping 用字体单位，与字号无关。** `hb_font_set_scale(font, upem, upem)`，所以 shaping 结果是未经 hint 的字体单位整数，JS 侧乘以 `size / upem` 得到逻辑像素。

- 缓存键：shaping 缓存的键是（Instance，特性，文本），不含字号，LRU 4096 条。
- 布局只依赖整数字体单位：在任何 UI 缩放、任何宿主上，测得的宽度都相同，ADR-0056 的确定性布局因此保持成立。
- 每段 shaping 带上脚本标签，以及样式里的 `lang`（缺省为 `en`）作语言标签。
- C 接口：

  ```c
  int  itx_face_load(const uint8_t* bytes, uint32_t len, uint32_t index, uint32_t hinting); // -> faceId
  int  itx_instance(int face, float wght, float opsz);                                       // -> instanceId（缓存）
  int  itx_shape(int inst, const uint16_t* utf16, uint32_t len, const char* features, uint32_t script, const char* lang); // -> 字形数
       // 输出缓冲：每个字形 {glyphId, cluster, xAdvance, xOffset, yOffset}，字体单位，均为 int32
  int  itx_glyph_for(int inst, uint32_t codePoint);                                         // 覆盖判断，0 = 没有
  void itx_metrics(int inst, int32_t* out);                                                  // upem、ascender、descender、lineGap、xHeight、capHeight（hhea）
  const uint8_t* itx_raster(int inst, uint32_t glyphId, uint32_t size26_6, uint32_t bin);   // -> {width, height, left, top} + 8 bit 覆盖率
  const char* itx_version(void);
  void* itx_alloc(uint32_t n); void itx_free(void* p);
  ```

- WASI 导入（`fd_write`、`proc_exit` 等）在 JS 侧做成空实现。
- 字节的取法：`new URL("../fonts/Inter.ttf", import.meta.url)` 与 `new URL("../wasm/icicle-text.wasm", import.meta.url)`。`file:` 协议用 `node:fs/promises` 读，其余用 `fetch`；Vite 会把它们当静态资源处理。

**光栅化：灰度，LIGHT hinting，横向 4 档亚像素。**

- 加载与渲染：`FT_Load_Glyph(FT_LOAD_TARGET_LIGHT | FT_LOAD_NO_BITMAP)` 只在纵向对齐像素网格，这几款字体都没有 `fpgm`，实际走的是自动 hinter，它也覆盖 CJK。随后 `FT_Outline_Translate(outline, bin * 16, 0)`，再 `FT_Render_Glyph(FT_RENDER_MODE_NORMAL)`。
- 字号：取设备像素的 26.6 定点值 `round(逻辑字号 × s × 64)`，允许小数字号（1.25× 下 13 px 就是 16.25 px），不取整到整数像素。
- `icon` 字族用 `FT_LOAD_NO_HINTING`。
- 不做 LCD 子像素，不做 stem darkening，也不做 SDF。

**Glyph Atlas 重写**（`packages/ui/src/text/glyph-atlas.ts`）：

- **格式与分页**：`r8unorm` 的 `texture_2d_array`，每页 1024×1024。开始只有 1 层，满了就新建层数加一的数组，用 `copyTextureToTexture` 搬旧层，最多 8 层（8 MiB）。实例里带层号，所以翻页不断批。
- **键**：（Instance，glyphId，字号 26.6，档位 0–3）。
- **打包**：每页一个 skyline 装箱器。字形四周留 1 texel 空隙，档位非 0 时横向多留 1 texel。
- **淘汰**：每个条目记录最后使用的帧号。插入失败且已有 8 页时，清空最久未用的那一页（最近使用帧最小，并且本帧没有用到），然后重新插入。8 页全是本帧在用时，这个字形本帧跳过，请求下一帧重画，同时警告一次。
- **上传**：新字形逐个 `queue.writeTexture` 自己的矩形，不再整张上传 4 MiB。
- **设备丢失**：按 ADR-0029 重建时，图集清空，字形在用到时重新光栅化。

**着色：编码空间混合，覆盖率做 gamma 与对比度校正。**

- **目标**：按 UI 渲染器的 ADR（`0062-ui-renderer-tree-and-interaction.md`），所有 UI 只画进非 `-srgb` 的 `rgba8unorm` 视图，在 sRGB 编码空间混合，所以文字的覆盖率校正只有一条路径，窗口 HUD 与世界空间 UI 里的同一段字粗细一致。
- **字形片元**：用 `textureLoad` 按整数 texel 1:1 读取，不再双线性采样，然后套 Zed 移植自 Windows Terminal `dwrite.hlsl`（MIT，保留版权行）的 `apply_contrast_and_gamma_correction`：gamma 1.8，灰度增强对比度 1.0，四个 gamma 比率在 CPU 侧算好，放进那份 ADR 留给字体的 `UiUniforms.text: vec4f`。字形实例里的图集页与 uv 也按那份 ADR 的槽位放。
- 这些值是引擎常量，不属于 Theme。

**像素对齐。** 设 `s` = 有效缩放 = 系统 scaleFactor × `uiScale`，设备坐标 = 逻辑坐标 × s。逻辑视口不取整、盒子各边取整、`snapStroke` 都按 UI 渲染器的 ADR；文字在此之上再加三条：

1. 文字行的基线：`baseline = round((行顶 + (行高 − (ascender + descender) × 字号) / 2 + ascender × 字号) × s)`，单位是设备像素，ascender 与 descender 取该字族主 Face 的 hhea 值。Inter 是 1984 / 494，upem 2048；JetBrains Mono 是 1020 / 300，upem 1000。同一行里 CJK 回退字形用同一条基线，不缩放。
2. 字形的笔位置是浮点的设备 x。`bin = round(frac(x) × 4)`，到 4 时进位到下一个整数像素、档位归 0。四边形放在 `floor(x) + left`、`baseline − top`，都是整数，所以纹素与像素 1:1。
3. 图标边长为 `round(size × s)` 设备像素，放在取整后盒子里的整数位置。

ADR-0060 的字号在四档缩放下的设备尺寸（字号 / 行高）。行高在这几档下都是整数，字号允许小数：

| Token | 1× | 1.25× | 1.5× | 2× |
|---|---|---|---|---|
| `type.caption` 11/16 | 11 / 16 | 13.75 / 20 | 16.5 / 24 | 22 / 32 |
| `type.body`、`type.bodyStrong`、`type.mono` 12/16 | 12 / 16 | 15 / 20 | 18 / 24 | 24 / 32 |
| `type.heading` 13/20 | 13 / 20 | 16.25 / 25 | 19.5 / 30 | 26 / 40 |
| `type.title` 15/20 | 15 / 20 | 18.75 / 25 | 22.5 / 30 | 30 / 40 |

**排版 API**（`packages/text/src/layout.ts`，纯 CPU，Node 里可测）：

```ts
interface TextStyle { family: string; size: number; weight?: Optional<number>; lineHeight: number; features?: Optional<readonly string[]>; lang?: Optional<string> } // 逻辑像素；features 如 "tnum"、"-calt"、"cv05"；lang 是 BCP 47，默认 "en"
interface TextSpan { text: string; style?: Optional<Partial<TextStyle>>; decoration?: Optional<"underline" | "composition"> }
interface TextLayoutOptions {
  maxWidth?: Optional<number>; wrap?: Optional<"none" | "word" | "anywhere">;  // 默认 none；anywhere 在任意字素边界断
  maxLines?: Optional<number>; overflow?: Optional<"clip" | "ellipsis" | "ellipsis-middle">; // 默认 ellipsis
  align?: Optional<"start" | "center" | "end">;
}
interface TextLayout {
  width: number; height: number; lineCount: number; truncated: boolean;
  minContentWidth: number; maxContentWidth: number; // 最宽的不可断片段；不换行时的宽度
  lines: readonly { baseline: number; width: number; start: number; end: number }[];
  glyphs: readonly { instance: number; glyph: number; x: number; line: number; span: number }[]; // x 为逻辑像素浮点
  caretRect(index: number): Rect; hitTest(x: number, y: number): number; selectionRects(start: number, end: number): readonly Rect[];
}
TextEngine.layout(content: string | readonly TextSpan[], style: TextStyle, options?: TextLayoutOptions): TextLayout // 按（内容，样式，选项）LRU 2048 条
```

- **节点上的字段**：UI 渲染器的 ADR 给节点留了 `text?: UiText`，本 ADR 定为 `UiText = { content: string | readonly TextSpan[]; style: TextStyle } & TextLayoutOptions`（不含 `maxWidth`，由布局给出）。控件直接写 `style: t.type.body`；`lang` 不写时取 `ctx.locale`。旧的 `fontSize`、`fontFamily`、`fontWeight`、`lineHeight`、`textAlign` 从 `UiStyle` 删除。
- **测量**：实现那份 ADR 的 `measure(availableWidth, mode)`。`exact` 与 `at-most` 按可用宽度换行或截断，`min-content` 返回 `minContentWidth`，`max-content` 返回 `maxContentWidth`。
- **索引**：字符串索引一律是 UTF-16 下标，并对齐到字素边界（`Intl.Segmenter` 的 grapheme 粒度）。光标、选区与命中测试都经 HarfBuzz 的 cluster 映射回字符串。
- **省略号**：用该段样式 shaping 出的 `…`（U+2026）。`ellipsis` 从行尾按字素删到放得下为止；`ellipsis-middle` 保留首尾各一半，用于资产路径。`maxLines` 的最后一行同样适用。
- **数字**：等宽数字由 `ui` 的默认特性 `tnum` 统一提供，Inspector 不再单独处理。`tnum` 以 HarfBuzz 特性区间只施加在数字串上：每段连续的 `0–9`，连同夹在两个数字之间的 `.`、`,`、`:`。Inter 的 `tnum` 也把连字符与减号换成等宽字形，整段施加时 `back-wall`、`realtime-gi` 这类名字会显示成 `back - wall`（外壳原型实测）；区间施加后数字照样等宽，名字里的标点保持比例字形。区间由排版层按文本算出，样式里仍只写 `tnum`。

**断行规则**（`packages/text/src/line-break.ts`，是 UAX #14 的一个子集）：

1. `\n`、`\r\n`、U+2028 强制换行。
2. 可断点有三类：空格串之后；字母后面的 `-` 与 U+2010 之后；以及任意两个 CJK 字符（汉字、假名、谚文、全角形式）之间，包括 CJK 与拉丁字母之间。
3. 避头：这些字符前面不断行：`、。，．：；！？）］｝〉》」』】〕〗〙〛’”…‥ー々〻・％` 和小写假名 `ぁぃぅぇぉっゃゅょゎァィゥェォッャュョヮヵヶ`，以及 ASCII 的 `)]}.,:;!?%`。
4. 避尾：这些字符后面不断行：`（［｛〈《「『【〔〖〘〚‘“`，以及 ASCII 的 `([{`。
5. 一个不可断的片段比行还宽时，在字素边界强行断开。
6. 不做标点悬挂、标点挤压（`halt`/`palt`）和中西文之间自动加空。

**输入法不在本 ADR 内。** 现状是：桌面 Host 用 X11 XIM 的 `XIMPreeditNothing` 风格，预编辑串画在输入法自己的浮窗里，浮窗位置由 `setImeState` 给出；上屏的文字经 GLFW 字符回调进来；Windows、macOS 与 Wayland 都没有内联预编辑。本 ADR 只保证排版层给出输入法需要的东西：`caretRect` 用于定位候选框，`decoration: "composition"` 用于画预编辑下划线。内联预编辑放到地图里"文本输入与 IME"那一项去定，到时选 XIM on-the-spot 回调、GLFW 补丁还是换窗口库。

**新增的协议能力**：在任何装了 `UiPlugin` 的 App 上新增 `ui.fonts {}`（read），返回 `{ engine: { freetype, harfbuzz, wasmSha256 }, faces: [{ family, name, source: "bundled" | "system" | "project", path?, sha256, axes }], instances: number, atlas: { pages, glyphs, evictions }, missing: number[] }`。其中 `missing` 是最近缺字的码点，最多 64 个。`ui` 加入引擎保留的 Namespace。截图工具与 agent 用它说明一张图是用哪些字画的。

**验证。**

1. **`packages/text` 单元测试**（Node，真 wasm、真字体，不需要 GPU）：
   - shaping：`AV` 的 advance 小于 `A` 与 `V` 之和；`tnum` 下十个数字等宽，且 `back-wall` 的宽度与不开 `tnum` 时相同；`中` 落到 Noto Sans SC；`“中文”` 的引号取自 Noto；Noto 不设坐标时的墨量（`一` 的覆盖率总和）与 400 坐标一致，且是 100 坐标的两倍以上。
   - 断行与避头尾：按表测试；省略号的两种模式；`caretRect`、`hitTest` 与 cluster 往返。
   - 字形金样：样张文本 `Hamburgefonstiv AV To 0123456789 中文排版，。「测试」` 覆盖 `ui`/`mono` × 400/500/600 × ADR-0060 的四个字号 × 1/1.25/1.5/2 × 4 档，每个位图的 sha256 存进 `packages/text/test/golden/glyphs.json`（`toMatchFileSnapshot`）；同时生成每个缩放一张的样张 PNG，供人看。
   - 清单：核对字体文件的 sha256、wasm 的体积和 `itx_version()`。
2. **跨宿主一致性**：`text.browser.test.ts` 在无头 Chromium 的 Worker 里加载同一份 wasm 和字体，算出的哈希必须与 `glyphs.json` 逐项相等。
3. **图集单元测试**：档位不同则键不同；淘汰从不动本帧用过的字形；第 9 页触发整页淘汰；只上传脏矩形。
4. **gpu-node**：用 UI 渲染器在 lavapipe 上把样张画进 `rgba8unorm`，四档缩放各与一张金样 PNG 比较（`host-node` 的 `compareImages`，每通道容差 1）；另断言每个字形四边形的左上角是整数设备像素，且同一字形在同一档位下的输出逐像素相同。
5. **整窗评审**：`icicle editor-shot` 增加 `--scale 1,1.25,1.5,2`，暗/亮主题各出一套，贴在每个文字相关切片的 PR 里，按 ADR-0058 的第 4 条原则检查。

## Considered Options

- **原生插件里接 HarfBuzz，浏览器用 Canvas2D**（调研的推荐）：拒绝。三个宿主变成两套实现，浏览器与桌面的截图不同；无头 Node 要先 CMake 构建原生插件才能出真字；HarfBuzz 进 CMake 后，Windows 与 macOS 的构建也得各自验证。
- **原生给桌面与 Node 用，同一份 C 再编一份 WASM 给浏览器**：拒绝。代码相同却要维护两套构建、两层绑定（N-API 与 WASM），性能上的好处又被 shaping 与图集缓存抵消了：编辑器的标签几乎都是静态的。
- **浏览器用 Canvas2D 的 `fillText`**：拒绝。Skia 的 hinting 与 FreeType 不同，结果还随操作系统变化；Canvas 拿不到 glyph id 和 cluster，也没有 `font-feature-settings`，做不了 `tnum` 与亚像素档位。
- **只用 HarfBuzz（harfbuzzjs 或 HarfBuzz 13 起的 `hb-raster`），不要 FreeType**：拒绝。省下约 400 KB，但没有 hinting，1× 屏上 11–13 px 的字发虚。`hb-raster` 只是覆盖率光栅器，没有自动 hinter。
- **Emscripten**：拒绝。它会生成 JS 胶水，还要配一套运行时；wasi-sdk 的 reactor 模块是一个纯 `.wasm`，导入只有几个可以空实现的 WASI 函数，Node、浏览器与 Worker 都用同一段 `WebAssembly.instantiate`。
- **LCD 子像素 AA**：拒绝。UI 会叠在 3D 画面上、画进离屏纹理和世界空间，背景不透明的前提不成立；还需要 `dual-source-blending`。
- **UI 正文用 SDF/MSDF**：拒绝。11–14 px 下明显比 hint 过的覆盖率位图软。将来做世界空间与可缩放画布的文字时，优先评估同一 HarfBuzz 里的 `hb-gpu`（Slug 算法，15.0 起不再是实验性），而不是离线 MSDF 图集。
- **Git LFS**：拒绝。`git archive` 打包只会带上指针文件，每个 agent worktree 也要多一次拉取；字体很少更新，直接入库的代价只是约 3.5 MB 的 pack。
- **打包 WOFF2**：拒绝。FreeType 要带上 Brotli，每次启动都要把 4 MB 的 CJK 解压一遍；网页传输本来就有 HTTP 压缩（这个 TTF gzip 后 2.4 MB），与 WOFF2 的 1.76 MB 相差不大。
- **完整 Noto Sans SC（17.8 MB）、静态 400 + 600 两个文件（约 4.5 MB）、只要 GB2312 一级字（3755 字）**：拒绝。前一个太大；第二个比限轴的可变字体更大，还没有 500；第三个在编辑器里常见的人名和地名上缺字太多。
- **Geist 或 IBM Plex Sans 作 UI 字体**：拒绝，理由见调研：Geist 字形覆盖少，也没有 opsz；Plex 风格偏人文。
- **在小数缩放下把字号取整到整数设备像素**：拒绝。那样测量就随缩放变化了，同一个布局在 1.25× 下会换行不同；LIGHT hinting 已经让 x 高度落在像素网格上。
- **图集继续双线性采样**：拒绝。纹素与像素对不齐，正是现在小数缩放下字发糊的原因之一。
- **单张 2048² 图集，满了整张清空**：拒绝。CJK 加上 4 档亚像素后会反复清空，造成同一帧内的抖动。
- **保留 5×7 位图回退**：拒绝。无头截图不可信就是它造成的；wasm 在 Node 里不需要 GPU 和原生构建，所以截图与文字测试直接用真字体。`packages/ui` 的纯布局单元测试照 UI 渲染器的 ADR 用等宽桩测量器，它不画字形。
- **CJK 字体按需懒加载**：拒绝。第一帧会画成豆腐块，截图也不再确定；体积敏感的场景用 `bundledFonts` 显式去掉。
- **无头宿主也走系统字体回退**：拒绝。截图会随机器上装了什么字体而变。
- **`tnum` 只在数值字段上开**：拒绝。ADR-0058 要求所有数字等宽，作为 `ui` 的默认特性最简单。
- **`tnum` 施加在整段文字上**：拒绝。Inter 的 `tnum` 同时改变连字符与减号，短横线命名的 Entity、Asset 与 Project 名会被拉开；只对数字串施加即可满足"数字等宽"。
- **内联输入法预编辑放进本 ADR**：拒绝。它取决于窗口库与各平台的输入法协议，与字形无关；本 ADR 只把排版层的接口留好。

## Consequences

- 修订 ADR-0056：动态字形图集改为 Text Engine 加本文的 Glyph Atlas，"浏览器与桌面视觉一致"从此在文字上逐字节成立。修订 ADR-0057：原生插件不再链接 FreeType，`font_rasterizer.cpp`、`fnRasterizeGlyph`、`getFontStatus` 与 `isSafeTrustedFontFile` 删除；`icicle editor-shot` 不再需要原生插件就能出真字。
- ADR-0065（图标体系）与本文一致：图标字体和界面字体一样由 Text Engine 加载，桌面不再走原生 FreeType，浏览器也不再走 `FontFace` + Canvas2D；`HostFontFamily` 已删除，`icon` 是 Text Engine 的字族 id；纯 Node 测试里图标也能画出真字形。图集键为（Instance，glyphId，字号 26.6，0）。
- ADR-0060 的 `type.*` Token 直接是 `TextStyle` 值；`theme.ts` 里的字号偏移随 Token 化一起消失。
- 新包 `packages/text`，包图允许边 `text: ["core"]`，`ui` 增加 `text`（`render` 也有，只在第一条 Screen Message 时动态加载，ADR-0070）。`core` 的 Host 接口去掉光栅器，新增可选的 `fontFallback`。
- 每个 JS realm 启动时要编译一次约 1.2 MB 的 wasm，并把约 5.1 MB 字体拷进 WASM 内存。桌面进程只做一次，各 App 共享；浏览器每个 Worker 各做一次。
- 改成在非 sRGB 目标上混合以后，旧主题里按线性混合调的半透明值作废；ADR-0060 的 Token 本来就按编码空间混合推导，不受影响。
- GB2312 以外的繁体字、日文汉字和生僻字：桌面靠系统回退；浏览器与无头宿主画 `.notdef`，并出现在 `ui.fonts.missing` 里。彩色 emoji 不支持，以后需要时再加一页 `rgba8unorm`。
- 升级 FreeType、HarfBuzz 或字体时，要重跑脚本、更新金样，并在 PR 里附四档缩放的样张对比。
