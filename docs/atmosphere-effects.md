# 氛围效果

`AtmosphereEffectContainer` 位于 `osu.Framework.Graphics.Containers`，将其子树作为氛围的作用对象。默认 `Effect = None`
，不改变画面。全局效果可以包住整个场景；只影响菜单背景或玩法背景时，只包住相应层。容器外的音符、HUD、按钮不受影响。

```csharp
var atmosphere = new AtmosphereEffectContainer
{
    RelativeSizeAxes = Axes.Both,
    Effect = AtmosphereEffect.DesertHeat,
    Scope = AtmosphereEffectScope.NonGameplay,
    Intensity = 0.8f,
    Child = background,
};

// 在调用方的场景变化事件里更新；框架不会猜测哪个 Screen 属于游玩。
atmosphere.IsGameplay = isGameplay;

// 可由菜单随机氛围系统、玩法 Mod 或动画控制器随时切换和调参。
atmosphere.Effect = AtmosphereEffect.OvercastRain;
atmosphere.OvercastRain = atmosphere.OvercastRain with { Density = 0.6f, Wind = -0.4f };

atmosphere.Effect = AtmosphereEffect.RisingParticles;
atmosphere.RisingParticles = atmosphere.RisingParticles with { Density = 0.45f, SwayAmplitude = 20 };
```

## 效果和参数

- `DesertHeat`：真实采样场景像素产生热浪折射。`DesertHeatSettings`：`Amplitude`（屏幕像素）、`Scale`、`Tint`（混色权重）。默认见
  `DesertHeatSettings.Default`。
- `Underwater`：两层流动焦散和蓝绿色调。`UnderwaterSettings`：`Scale`、`Brightness`、`Tint`。默认见
  `UnderwaterSettings.Default`。
- `OvercastRain`：分层细雨、风向偏移、阴天去饱和与压暗。`OvercastRainSettings`：`Density`（单元区间占用阈值，0–1）、`Wind`、
  `Cloudiness`。
- `UnderwaterLightCurtain`：海底平视视角的蓝青薄光幕。`UnderwaterLightCurtainSettings`：`Scale`、`Brightness`、正数 `Falloff`
  （纵向衰减指数）、`Sway`。
  可与 `Underwater` 独立选择。
- `RisingParticles`：粒子从容器底部向上循环，沿平滑曲线左右摆动。`RisingParticlesSettings` 包含密度 `Density`（默认 0.35）、
  横向摆动幅度 `SwayAmplitude`（像素，默认 16）、随机粒径 `MinSize` / `MaxSize`（像素，默认 1 / 3.5）、呼吸幅度
  `BreathingAmplitude`
  （默认 0.3）、熄灭随机幅度 `ExtinguishRandomness`（默认 1）、基础色 `BaseColour`（默认柔和绿）和随机色幅度 `ColourVariation`
  （默认 0.15）。熄灭随机幅度为 1 时粒子上升到顶部后淡出，为较小值时在随机距离后淡出；呼吸只调制粒径和亮度。
- `Fireflies`：萤火在各自随机中心附近平滑游移，并以呼吸幅度调制大小和亮度。`FirefliesSettings` 提供与上升粒子相同的密度、粒径、
  呼吸、基础色和随机色设置；移动随机范围改为像素半径 `MovementRadius`（默认 24），默认粒径为 1 / 3.5 像素。默认色为暖黄色，默认密度为
  0.15。
- `RainOnWater`：对容器捕获的画面生成随机落点、多道明暗交替的同心波纹和轻微像素折射；它不生成水体，调用方应将水面背景放入容器。
  `RainOnWaterSettings` 包含雨量 `Density`（默认 0.35）、波纹半径 `RippleSize`（像素，默认 60）和折射强度 `RefractionStrength`
  （默认 0.35）。
- `BlackHole`：通过引力透镜弯曲背景光路，并从一条薄吸积盘的近侧和远侧计算发光，形成黑色视界、水平前景盘和上下方环绕光弧。
  `BlackHoleSettings` 包含视界半径 `Radius`（像素，默认 120）、吸积盘厚度 `DiskWidth`（像素，默认 24）、吸积盘亮度
  `DiskBrightness`（默认 1.4）、背景透镜强度 `LensingStrength`（默认 0.6）以及容器内归一化中心坐标 `CentreX` / `CentreY`（默认
  0.5 / 0.5），以及吸积盘开关 `AccretionDiskEnabled`（默认 `true`）。坐标范围为 [0, 1]，原点位于容器左上角。将半径设为 0
  可关闭整个效果，将吸积盘开关或亮度设为 0 可关闭吸积盘，将透镜强度设为 0 可停止背景变形。
- `Intensity`：整体强度；为 0 时完全直通。`AnimationSpeed`：为 0 时冻结氛围动画，可为负以倒放。
- `PreviewTime`：可空的固定预览时间（秒），须为有限且可写入 shader `float` 的值；`null` 恢复实时推进。
- `Scope`：`Global`、`Gameplay`、`NonGameplay`。`IsGameplay` 默认 `false`；`IsEffectActive` 可查询当前是否生效。

在 update 线程修改属性。赋值校验只反映着色器与运行契约，而非某一消费端 UI：`NaN` / `Infinity`、未定义枚举、正数 `Falloff`、
着色器中以 `step(hash, value)` 实现的占用阈值（各 `Density`）须在 **[0, 1]**、粒子 `MinSize` ≤ `MaxSize`、颜色分量为有限值。其余标量有限即可。
非法赋值会抛出 `ArgumentOutOfRangeException` 并保留原参数。各 `*Settings` 的类型注释说明单位与含义；默认见 `Default`。

```csharp
atmosphere.Effect = AtmosphereEffect.UnderwaterLightCurtain;
atmosphere.UnderwaterLightCurtain = UnderwaterLightCurtainSettings.Default with
{
    Brightness = 0.6f,
    Falloff = 1.5f,
};

atmosphere.Effect = AtmosphereEffect.Fireflies;
atmosphere.Fireflies = FirefliesSettings.Default with
{
    Density = 0.2f,
    MovementRadius = 32,
    BaseColour = new Color4(1, 0.9f, 0.45f, 1),
};
```

## 绘制行为

生效时复用一个场景帧缓冲，再用对应着色器合成；不依赖后端特定的 backbuffer 抓取。透明区域保留透明，热浪不会采样容器之外的其他场景。父容器裁剪继续生效。

`Effect = None`、`Intensity = 0` 或范围不匹配时，直接绘制现有子树，不分配帧缓冲，已分配的缓冲在 draw
线程延迟释放。切换效果不会移除、重新加载或重设子节点。生效时容器自身的颜色和透明度在合成阶段应用一次；与其他离屏容器一样，半透明的重叠子节点按整体分组混合。

效果只处理 `AtmosphereEffectContainer` 的子树。要弯曲背景图并让 UI 保持原样，只把背景图放进氛围容器，再把 UI
作为容器外的同级元素绘制。黑洞透镜强度设为 0 时，背景不做光路变形，黑色视界和吸积盘仍绘制；吸积盘亮度设为 0 时，背景透镜和视界仍生效。

本组件不负责随机氛围调度、游戏设置持久化或玩法判定；这些逻辑由调用方控制。同一场景可放置多个独立实例，也可以嵌套使用。

## 可视化调试

运行 `dotnet run --project osu.Framework.Tests`，在 Test Browser 搜索 `AtmosphereEffects`，打开 `TestTune`。

左侧为原图，右侧为氛围效果。测试步骤面板提供所有氛围参数、强度、场景范围、模拟游玩状态、动画速度、固定时间、透明度、圆角和恢复默认。滑块边界仅用于调参预览，不构成
API 参数范围。切换氛围后相应参数即时生效；网格用于观察真实折射，动态方块用于确认氛围暂停时内容仍会更新。底部按钮演示容器内输入和独立前景。

`TestSwitchingPreservesChildrenAndInput` 和 `TestAnimationClock` 同时作为可交互测试和 NUnit 自动化回归用例。

点击 `preview underwater light curtain`，或运行 `TestUnderwaterLightCurtainPreview`，可切换到深海蓝渐变背景，左侧为原图，右侧为蓝青光帘。
点击 `wide light curtain preview` 可展开为宽幅预览。两个光幕预览入口都会恢复实时播放，顶部显示 `Live`、`Fixed` 或 `Paused`
。可以用 `freeze at preview time` 定格，或用 `resume live animation` 继续。
`curtain:` 开头的四个滑块调节褶皱尺度、亮度、向下衰减和摆动。点击 `use comparison grid` 恢复网格背景。

## 性能基准

在支持 Offscreen GPU 的机器上，对比无氛围基线与高密度新效果：

```powershell
dotnet run --project osu.Framework.Benchmarks -- --atmosphere-effects
```

每种情景预热 60 帧并采样 240 帧，分别报告 update、CPU draw-submit、GPU wait 和总帧耗时的 p50/p95/p99。

参考测量（Direct3D11 / AMD Radeon RX 6800，1280×720）：

总帧耗时 (ms)

| 情景     |   p50 |   p95 |   p99 |
|----------|------:|------:|------:|
| 无氛围   | 0.346 | 1.143 | 1.562 |
| 上升粒子 | 0.443 | 1.422 | 1.851 |
| 萤火     | 0.451 | 1.487 | 5.314 |
| 水面雨   | 0.623 | 1.688 | 2.246 |

GPU wait (ms)

| 情景     |   p50 |   p95 |   p99 |
|----------|------:|------:|------:|
| 无氛围   | 0.235 | 1.045 | 1.441 |
| 上升粒子 | 0.300 | 1.237 | 1.684 |
| 萤火     | 0.305 | 1.326 | 4.796 |
| 水面雨   | 0.445 | 1.509 | 1.975 |

## 自动验证

```powershell
dotnet test osu.Framework.Tests --filter 'FullyQualifiedName~AtmosphereEffectContainerTest|FullyQualifiedName~AtmosphereShaderTest|FullyQualifiedName~TestSceneAtmosphereEffects'
```

普通测试覆盖场景矩阵、参数与枚举校验、实例隔离、uniform 布局、交互、时钟，以及 GLSL / ESSL / HLSL / MSL 实际交叉编译；Windows
下还验证 HLSL 字节码编译。

`TestSceneAtmosphereEffectsLoading` 使用真实 Test Browser 加载流程，覆盖首次打开、热重载、重置场景，以及全部 45
个参数滑块的初始化、修改和恢复默认。

GPU 测试是显式用例，需要桌面和相应图形后端。每次命令启动独立测试进程，因为后端环境变量在进程初始化时读取。

```powershell
$env:OSU_GRAPHICS_RENDERER = 'gl'
$env:OSU_GRAPHICS_SURFACE = 'OpenGL'
dotnet test osu.Framework.Tests --filter 'FullyQualifiedName=osu.Framework.Tests.Ez.AtmosphereEffectRenderingTest.TestRenderAtmosphere'

$env:OSU_GRAPHICS_RENDERER = 'veldrid'
$env:OSU_GRAPHICS_SURFACE = 'Direct3D11'
dotnet test osu.Framework.Tests --no-build --filter 'FullyQualifiedName=osu.Framework.Tests.Ez.AtmosphereEffectRenderingTest.TestRenderAtmosphere'
```

GPU 用例验证八种效果改变画面、不同时间有动画、固定时间可复现、零强度直通、场景切换、透明区域、颜色与透明度、父级圆角、子树外画面和前景不受影响，以及改变尺寸与旋转。
光帘额外验证上部增亮高于下部；粒子和萤火验证随机颜色、尺寸与参数响应；水面雨验证波纹和折射。宽幅光幕会在多个时间点验证运动，Test
Browser 也会验证从定格和零速恢复实时播放后的画面变化。截图保存在测试工作目录的
`atmosphere-screenshots/<backend>/` 并附加到测试结果；测试不会自动在无 GPU 的 CI 中执行。
