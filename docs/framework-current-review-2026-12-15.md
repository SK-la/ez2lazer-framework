# ez2lazer-framework 当前分支复审

审查日期：2026-12-15
审查方式：只读静态审查；未运行测试或移动平台任务。P1 跟进时执行了 Framework Release 构建。

## 基线

- 仓库：`E:\BASE CODE\GitHub\Ez2Lazer\ez2lazer-framework`
- 分支：`master`
- `HEAD`：`ba3e3b6d129944d5ca4ad8ef19933ba09237d2d3`
- `origin/master`：`0d9d255d3c3989dec8dc405056b22df618a8053d`
- 分支差异：`origin/master...HEAD` 为 `0 1`，唯一提交是 `ba3e3b6d 升级 Veldrid 图形依赖`。
- 当前提交只改 `osu.Framework/osu.Framework.csproj`：`ez2lazer.Veldrid` 从 `2026.1110.2` 升至 `2026.1215.0`，
  `Vortice.D3DCompiler` 从 `2.4.2` 升至 `3.9.0`。
- 核查开始时工作区干净。此前字体栈提交已进入 `origin/master`，下列字体问题不是上述唯一提交引入。

## 发现

### P1（撤销）：Vortice API 不兼容初判不成立

**状态：复核后撤销；没有确认到当前提交引入的 P1 源码缺陷。**

- 最初判断只依据 XML 文档中的底层 `D3DCompile` 绑定，未覆盖程序集中的托管便捷 overload。
- 对本机 `Vortice.D3DCompiler 3.9.0` 程序集做只读反射后，确认仍有
  `Compiler.Compile(ReadOnlySpan<byte>, ShaderMacro[], Include, string, string, string, ShaderFlags, out Blob, out Blob)`
  overload；
  `ShaderCompilationStore.cs:109` 的 `byte[]` 参数可转换为 `ReadOnlySpan<byte>`，其余参数数量与类型匹配。
- `dotnet build osu.Framework/osu.Framework.csproj -c Release --no-restore` 成功：0 警告、0 错误。未运行测试。
- 结论：无需改动 HLSL 编译调用，也没有基于此误报创建源码修复提交。

### P2：CBDT 固定 strike 未按目标分辨率缩放

**状态：`origin/master` 已有；高置信度静态缺陷，运行时未验证。**

- `osu.Framework/Text/OutlineFont.cs:128-132` 中默认 `Resolution=100`，`getEmResolution()` 得到 84；
  `OutlineFont.cs:503-519,1576-1603` 选择最近的 fixed strike 并调用 `FT_Select_Size`。
- FreeType metrics 与 PNG fallback 使用该 strike 的原生像素值：`OutlineFont.cs:1165-1185,1399-1464`、
  `CbdtPngGlyphReader.cs:99-118,130-165`。进入 glyph 时只应用 `1 / ScaleAdjust`（
  `osu.Framework/IO/Stores/FontStore.cs:1575`），没有根据所选 strike ppem 与目标 84px 的比率补偿。
- 触发条件：字体只提供与目标 em 尺寸不相等的 bitmap strike。影响：emoji advance、偏移和位图显示尺寸相对字体行高不一致。
- 建议：统一把固定 strike 的 metrics 与位图按目标 ppem 缩放，或明确将实际 strike ppem 纳入 glyph scale 和 baseline；增加非精确
  strike 尺寸的静态测试用例。

### P2：形状化路径把 `SpriteText` 中的 LF/CR 当作显式换行

**状态：`origin/master` 已有；高置信度静态契约回归。**

- `SpriteText.AllowMultiline` 文档明确 `\n` 不触发行换行（`osu.Framework/Graphics/Sprites/SpriteText.cs:225`）。默认
  multiline builder 路径在 `SpriteText.cs:1418-1422`；非 fixed-width 文本会在 `TextBuilder.cs:172-186` 优先调用 shaped
  store。
- `FontStore.tryShapeText()` 将 CR/LF 拆成段落并写入 `NewLinesBefore` / `TrailingNewLines`（
  `osu.Framework/IO/Stores/FontStore.cs:830-906`）；`TextBuilder` 消费该 metadata 并调用 `AddNewLine()`（
  `osu.Framework/Text/TextBuilder.cs:315-339`）。
- 触发条件：FontStore 成功 shape 的非 fixed-width 文本含 LF/CRLF。影响：`SpriteText` 被布局为多行，自动高度和父布局结果与公开契约不符。固定宽度或
  shape 失败的 fallback 路径不一定触发。
- 建议：在 `SpriteText` 传入 shaping 前按公开契约处理 LF/CR，或调整接口契约及调用方；补充 shapable font 下的 `SpriteText`
  行为覆盖。

### P2：Linux 系统字体功能依赖与 native asset 选择不匹配

**状态：继承风险；框架静态证据强，Linux 运行时及应用发布选择未验证。**

- `osu.Framework/osu.Framework.csproj:22-27` 引用 `SkiaSharp.NativeAssets.Linux.NoDependencies`。系统字体目录/样式使用
  `SKFontManager.Default.FontFamilies`、`GetFontStyles`（`osu.Framework/Text/SystemFontCatalog.cs:101-126`），系统 fallback
  使用 `MatchCharacter`（`osu.Framework/IO/Stores/SystemFontFallbackStore.cs:69-72`）。
- SkiaSharp 官方 package 文档说明 Linux 系统字体枚举依赖 fontconfig，NoDependencies 变体不携带该依赖；当前 Framework
  功能路径依赖系统字体管理器。
- 触发条件：Linux consumer 最终使用此 NoDependencies native asset 且调用系统字体枚举或
  fallback。影响可能是系统字体列表为空或系统字体字符匹配不可用；具体 API 结果未在 Linux 运行时确认。Framework 是库，应用侧最终
  native asset 选择不在本仓库审查范围内。
- 建议：确认应用的 Linux 发布图包含可用 fontconfig 的 Skia native asset；把运行时依赖要求写入 package/consumer 校验，避免仅从
  Framework 的单体项目图推断最终发布结果。

### P2：Linux HarfBuzz managed/native 版本不一致

**状态：继承风险；版本差异已由本机 `project.assets.json` 确认，ABI 影响未验证。**

- Framework 直接引用 `HarfBuzzSharp 15.0.0.100`（`osu.Framework/osu.Framework.csproj:27`）；本机
  `osu.Framework/obj/project.assets.json`（2026-12-15 生成）解析到 Linux `HarfBuzzSharp.NativeAssets.Linux 14.4.0`，并显示它由
  `Svg.Skia 5.2.5` 的传递依赖引入。
- Linux 模块初始化加载 `libHarfBuzzSharp.so` 并将该句柄设置为 HarfBuzzSharp assembly 的 resolver（
  `osu.Framework/Platform/Linux/Native/HarfBuzzNative.cs:24-36`）。
- 触发条件：Linux 执行 HarfBuzz managed 15.0.0.100 所调用的 native API。影响可能是符号缺失或 ABI 不一致；本次没有逐个对照导出符号，也未运行
  Linux。
- 建议：使 Linux native 与 managed 版本一致，并在依赖锁定/包图检查中覆盖 Linux RID。不要把版本差异直接写成已复现的 native
  崩溃。

### P2：FontAwesome 顶层 `Get()` 名称无法命中内置三种 face

**状态：条件性 Framework API 问题；源码匹配链确定，应用侧调用未验证。**

- `FontAwesome.Get(int)` 返回 `FontName="FontAwesome"` 且不带 weight（
  `osu.Framework/Graphics/Sprites/FontAwesome.cs:16`）；`.Solid/.Regular/.Brands.Get()` 分别附加对应 weight（同文件
  `20,2160,2925`）。
- Framework 注册的 face 名为 `FontAwesome-Solid`、`FontAwesome-Regular`、`FontAwesome-Brands`（
  `osu.Framework/Game.cs:225-227`）。glyph source 以 `FontName.EndsWith(requestedFontName)` 匹配（
  `osu.Framework/IO/Stores/FontStore.cs:1747`）；`SpriteIcon` 原样用传入的 `FontName` 查找（
  `osu.Framework/Graphics/Sprites/SpriteIcon.cs:38-55`）。
- 触发条件：调用方把顶层 `FontAwesome.Get()` 结果交给只注册这三份内置 face 的 FontStore。此时无法选中这三份资源，可能 miss
  或依赖其它 fallback。Framework 内未找到该顶层入口的消费调用；Ez2Lazer 应用侧调用未验证。
- 建议：明确顶层 API 对应的实际 face，或使该入口返回可解析的 weight/name；补充三 face 同时注册时的选源用例。未核实应用调用前，不据此断言应用可见故障。

### P2：OT-SVG PlutoSVG native 文件缺少部分桌面 RID

**状态：静态包清单确认的兼容性缺口；运行时影响未验证。**

- HEAD 只包含 `osu.Framework/runtimes/linux-x64/native/libplutosvgft.so` 和
  `osu.Framework/runtimes/win-x64/native/plutosvgft.dll`；resolver 同时探测 Windows/Linux ARM64 与 macOS 路径（
  `osu.Framework/Text/NativePlutoSvgFt.cs:181-229`）。
- native 注册失败会 soft-fail，并记录 OT-SVG 不可用（`NativePlutoSvgFt.cs:38-89`）；OT-SVG glyph 路径可能继续返回
  `FT_Err_Missing_SVG_Hooks`（`OutlineFont.cs:1396-1413,1490-1492`）。
- 影响限定为依赖 OT-SVG hooks 的字体彩色 glyph；不等同于 CBDT/CBLC 支持缺失。
- 建议：按实际支持的桌面 RID 提供 native 文件，或明确限制并检查 OT-SVG 支持矩阵。未做 macOS/ARM64 构建或运行。

### P2：嵌套 glyph store 可能过早终止整 cluster 的 outline shaping

**状态：条件性 Framework 扩展风险；应用实际使用情况未验证。**

- `FontStore.AddStore()` 接受实现 `ITexturedGlyphLookupStore` 的嵌套 store（
  `osu.Framework/IO/Stores/FontStore.cs:404-413`；接口为 public）。`TrySelectOutlineGlyphStoreForCluster()` 遇到非
  `FontStore` nested store 会直接返回 false；若一个 nested `FontStore` 仅声明 cluster 主 codepoint 有 glyph，也会在未尝试较低优先级
  store 前返回 false（`FontStore.cs:1205-1214`）。
- 调用方随后走 `appendFallbackCluster()` 的逐 glyph fallback（`FontStore.cs:962-965,1079`），因此影响是该 cluster 失去完整
  HarfBuzz shaping/上下文行为，不一定是字符完全不可见。
- 触发条件：consumer 注入非 `FontStore` glyph lookup store，或高优先级 face 只覆盖 cluster 部分字符，而低优先级系统/应用
  outline face 可完整覆盖 cluster。
- 建议：按 cluster 完整覆盖情况继续搜索低优先级 store；至少增加跨 nested store 的组合符/上下文 shaping 用例。当前仓库没有验证到应用侧触发。

### P3：shaped truncation 可能在省略号前保留尾随空白

**状态：`origin/master` 已有；静态代码路径确定，视觉影响条件性。**

- shaped path 以 cluster 边界截断后，在 `osu.Framework/Text/TruncatingTextBuilder.cs:132-145` 直接拼接
  `source.Text[..prefixEnd] + EllipsisString`，未裁掉边界空白；旧 glyph path 则会在追加省略号前移除末尾空白（同文件
  `178-192`）。
- 触发条件：shaped 文本恰在空格/tab cluster 后截断。影响是省略号前出现多余间距，并与旧路径行为不一致。
- 建议：在 shaping 和宽度检查前按旧路径语义移除尾随空白，并测试空格及 tab cluster。

### P3：传统 RGBA glyph atlas 仅清查找缓存，不回收 atlas 区域

**状态：继承的资源增长风险；不是 R8 glyph pool，也不能据此认定运行时首屏 atlas 已满。**

- `FontStore` 使用 4096 RGBA atlas（`osu.Framework/IO/Stores/FontStore.cs:226-234`）。前缀缓存清理只移除 lookup cache（
  `osu.Framework/Graphics/Textures/TextureStore.cs:352-367`）；`ClearCache()` 默认不 dispose atlas（
  `TextureStore.cs:433-447`）。atlas 所有页面都满后会新增 backing texture，注释指出会增加 texture bind 并打断 batch（
  `osu.Framework/Graphics/Textures/TextureAtlas.cs:144-159`）。
- 触发条件：动态增删 font source、失效 lookup 后反复加载不同 glyph 集。影响可能是 RGBA atlas 页数与 GPU 资源增长、跨页文本
  batch 增多。
- 建议：验证真实 source churn 后再考虑可回收设计；单次清 cache 不代表释放 atlas。此静态风险不证明用户观察到的两个 4096
  atlas 已满，也不涉及 R8 pool 分页。

### P3：SpriteText 异步测量期间可能先使用估算宽度

**状态：未证实的布局风险；没有运行时或集成测试证据。**

- glyph 准备未就绪且无旧 character 时，`SpriteText.computeCharacters()` 暂用 `Font.Size * displayedText.Length`
  估算宽度，ready 后再提交 glyph 实际边界（`osu.Framework/Graphics/Sprites/SpriteText.cs:577-584,696-706`）。
- 触发条件：父布局在 glyph preparation 完成前读取自动宽度。可能造成一次布局重算或位置变化；screen 首绘 hold
  可能遮住可见差异，但静态证据不足以判定闪烁/首帧空白。
- 建议：增加覆盖 SpriteText、父布局与实际 glyph 上传时序的集成测试；现有首屏与异步组测试只覆盖 retain/release
  或计数器，不覆盖该集成时序。

## 其他审查结论

- **HarfBuzz、UTF-16 cluster 与 bidi：**静态复核了 shaping、cluster 组装、glyph ID 到 `OutlineGlyphStore` 的查找路径；未确认
  UTF-16 cluster 偏移或 glyph ID 映射缺陷。上列 newline 与 nested store 问题除外；复杂文本运行效果未执行验证。
- **wrap、ellipsis、metrics、RTL：**未确认其他独立缺陷；已列 shaped truncation whitespace。未运行测试。
- **FontStore 优先级与 cache：**新增 nested store 会插入系统 fallback 之前（`FontStore.cs:428-436`），未复现系统 fallback
  遮蔽后加应用字体。generation/cache invalidation 未确认并发缺陷。
- **系统字体 face ownership/cache：**每个 face 使用独立 cache 名；Skia typeface、活动 stream、FreeType close callback 与
  HarfBuzz Blob 的静态所有权路径未发现确定释放错误。多线程 native 生命周期未运行验证。
- **R8 / RGBA 与 renderer：**未发现把 RGBA glyph 纳入 R8 pool 或 GL、Veldrid/Deferred 上传队列的确定缺陷。RGBA 有色 glyph
  继续走传统纹理路径；pool 页与 4096 RGBA atlas 是两套资源。
- **CBDT/CBLC：**兼容解析器只覆盖 CBLC indexSubTable format 1 + CBDT imageFormat 17，且只匹配所选 ppem（
  `CbdtPngGlyphReader.cs:20-21,50-64,168-179`）；其他格式依赖 FreeType 原生支持。现有 `OutlineCbdtEmojiTest.cs:15-58` 只静态覆盖
  Twemoji raster 与 Harmony probe，未覆盖非精确 strike 缩放、其他格式及异常表。
- **项目/测试差异：**当前唯一分支提交没有新增或修改测试源码。只静态检查了已有测试覆盖；没有运行任何测试。
- **应用侧和移动平台：**Ez2Lazer 应用调用点、consumer 最终 native asset 图未在本仓库验证；Android/iOS 不在审查范围，未构建或测试。

## 结论与记录

后续复核撤销了 Vortice API 不兼容的 P1 初判：当前调用匹配 `3.9.0` 的实际程序集 API，
Framework Release 构建通过。其余缺陷/风险均存在于当前 Framework 基线，但不由唯一分支提交引入；
修复建议按上文 P2、P3 排序。没有证据证明任何用户运行时观测已被修复或由单一根因造成。

本轮进行 10+ 个独立静态角度的并行复核，并由主审重新核对基线、diff、关键调用链和行号；执行了 Rider 文件级
ReSharper 检查及 Framework Release 构建，没有运行测试。工作区在报告创建前干净；本报告是本轮唯一工作区改动，
无源码变更。
