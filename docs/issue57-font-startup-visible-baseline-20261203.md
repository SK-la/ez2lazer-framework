# Issue #57 首屏字体就绪基线

日期：2026-12-03。Framework `codex/font-kerning-cache`，当前工作树基于提交 `599efe348`。Windows 11、.NET 11 Release、D3D11、AMD
Radeon RX 6800，960×720 offscreen host。

## 方法与边界

命令为
`--sprite-text-startup-visible <embedded|file|cached-file> <legacy|r8> [samples] [font-size] [inherit|none]`。固定字体为
embedded
variable Roboto-Regular TTF（468,308 B）；`file` 与 `cached-file` 使用逐字节校验相同的临时文件。

每组 10 个样本，每个样本使用 fresh child process。父进程在 `Process.Start` 前计时，收到子进程首个有效 SpriteText 帧的
stdout 标记时停止；另报告 `Host.Run` 到同一标记的时间。文件由父进程读回预热 OS 文件缓存；每组先运行一个丢弃的子进程预热
shader cache。因此这是 warm disk/shader cache 下的 fresh-process 首屏，不是冷磁盘启动。进程启动计时包含进程创建、调度和
stdout 标记传递。

固定语料从 Roboto 标题抽取 80 个不同 ASCII scalar，按每行 4 个字符排列。行距为 `max(28, font-size + 8)`；仅创建覆盖 720px
视口的行，包含底部部分可见行。默认 21px 创建 25 行，首 20 行包含全部 80 个不同字符；42px 创建 15 行，只请求视口内的 60
个不同字符。计时终点要求 face ready、所有这些 SpriteText 行加载、有 SpriteText draw call，且其字形纹理均 `UploadComplete`。

各组报告 nearest-rank p50/p95/p99。样本数为 10 时 p95 与 p99 都等于样本最大值。托管分配是 `GC.GetTotalAllocatedBytes` 从
`Host.Run` 前至标记的差值；heap 与 working-set 是同一时刻的前后差，不是峰值或 GC 后保留大小。跟踪纹理 payload 是 host 生命周期中
Framework 两类 Veldrid texture 计数之和的逐帧峰值，包含 fallback texture，不代表驱动报告的 VRAM。上传 region/pixel 是
Renderer 全部纹理上传的计数，不专属于字形；像素数不是上传字节数，也不测 GPU 上传耗时。

像素验证在计时标记后等待 8 帧再捕获完整 960×720 图像；比较器也覆盖完整视口。以下时间/内存是本机探索基线，不应外推到其他设备、renderer
或语料。

## 首屏延迟

单位 ms；每格为 p50 / p95 / p99。

| 来源        | 模式   |  Process.Start → 首个有效帧 |       Host.Run → 首个有效帧 |                  Face ready |
|-------------|--------|----------------------------:|----------------------------:|----------------------------:|
| embedded    | Legacy | 1283.31 / 1460.49 / 1460.49 | 1138.43 / 1274.80 / 1274.80 |  989.73 / 1110.13 / 1110.13 |
| embedded    | R8     | 1212.23 / 1318.17 / 1318.17 | 1093.32 / 1169.77 / 1169.77 |  977.13 / 1055.01 / 1055.01 |
| file        | Legacy | 1352.86 / 1449.86 / 1449.86 | 1175.36 / 1319.00 / 1319.00 | 1015.23 / 1125.12 / 1125.12 |
| file        | R8     | 1259.63 / 1319.16 / 1319.16 | 1134.17 / 1199.70 / 1199.70 | 1015.35 / 1086.23 / 1086.23 |
| cached-file | Legacy | 1290.42 / 1354.30 / 1354.30 | 1156.17 / 1226.67 / 1226.67 |  998.23 / 1072.31 / 1072.31 |
| cached-file | R8     | 1207.73 / 1344.78 / 1344.78 | 1081.68 / 1156.89 / 1156.89 |  971.27 / 1036.36 / 1036.36 |

## 分配与内存

单位为十进制 MB；每格为 p50 / p95 / p99。

| 来源        | 模式   |     Managed allocated |    Managed heap delta |        Working-set delta |
|-------------|--------|----------------------:|----------------------:|-------------------------:|
| embedded    | Legacy | 74.21 / 74.24 / 74.24 | 74.22 / 74.25 / 74.25 | 204.40 / 204.72 / 204.72 |
| embedded    | R8     |    7.03 / 7.08 / 7.08 |    7.05 / 7.10 / 7.10 |    69.87 / 70.14 / 70.14 |
| file        | Legacy | 74.21 / 74.25 / 74.25 | 74.22 / 74.26 / 74.26 | 204.44 / 204.71 / 204.71 |
| file        | R8     |    7.03 / 7.07 / 7.07 |    7.05 / 7.08 / 7.08 |    69.62 / 70.48 / 70.48 |
| cached-file | Legacy | 74.68 / 74.71 / 74.71 | 74.69 / 74.72 / 74.72 | 204.91 / 205.33 / 205.33 |
| cached-file | R8     |    7.50 / 7.55 / 7.55 |    7.51 / 7.56 / 7.56 |    69.98 / 70.51 / 70.51 |

## 纹理与上传

每格为 p50 / p95 / p99。payload 单位 MiB；region/pixel 是标记前 Renderer 通用计数，各配置 10 次一致。

| 模式   | Tracked native texture payload peak | Upload regions | Upload pixels |
|--------|------------------------------------:|---------------:|--------------:|
| Legacy |                        64 / 64 / 64 |             81 |       391,162 |
| R8     |                        32 / 32 / 32 |             80 |       231,505 |

## 结论与待查

- R8 明确减少此 workload 的托管分配、working-set 增量和 tracked texture payload。第二轮顺序复测的六组中，R8 首屏 p50/p95
  都较快，但第一轮 embedded p50 曾比 Legacy 慢约 27ms，方向相反。样本尚未随机交错配对，进程/设备噪声明显，不能据此认定稳定的首屏延迟收益。
  当前可证实的是该负载的内存与上传量收益，视觉等价和跨批次稳定性仍未成立。
- `cached-file` 没有稳定端到端收益。R8 下它比 `file` 多约 0.48 MB 托管分配，p95 首屏也更慢；不支持无条件缓存整份字体字节。
- Legacy 与 R8 的完整首屏图像 hash 各自稳定，但两种模式不等价。正常混合下完整视口有 7,437 / 691,200 像素不同；前景并集内
  98.17% 像素不同，阈值可见像素为 5,391 / 4,351。无混合诊断下有 7,356 / 691,200 像素不同；前景并集内 56.69% 不同，alpha
  总量分别为 173,858,419 / 173,883,498。无混合设置只用于诊断，不代表游戏正常混合观感。
- 现有 GPU 对照只逐像素验证了单个 `a` 在 10/21/42px 下的采样 alpha；CPU coverage 数据测试覆盖可打印 ASCII，但都没有验证 80
  字符经真实 SpriteText 布局与绘制后的等价性。当前启动基线没有启用 mask，因此 vertex-mask 假设不能解释这组差异；masked
  parent
  下两条路径的 parity 仍未验证。差异根因仍未知，不能据此更换生产渲染默认值。

## 复现与后续

```powershell
dotnet run --project osu.Framework.Benchmarks/osu.Framework.Benchmarks.csproj -c Release --no-build --no-restore -- --sprite-text-startup-visible embedded legacy 10
dotnet run --project osu.Framework.Benchmarks/osu.Framework.Benchmarks.csproj -c Release --no-build --no-restore -- --sprite-text-startup-visible embedded r8 10
dotnet run --project osu.Framework.Benchmarks/osu.Framework.Benchmarks.csproj -c Release --no-build --no-restore -- --sprite-text-startup-visible embedded legacy 3 21 none
dotnet run --project osu.Framework.Benchmarks/osu.Framework.Benchmarks.csproj -c Release --no-build --no-restore -- --sprite-text-startup-visible embedded r8 3 21 none
dotnet run --project osu.Framework.Benchmarks/osu.Framework.Benchmarks.csproj -c Release --no-build --no-restore -- --compare-startup-captures <legacy.png> <r8.png>
```

其他字体来源将 `embedded` 换成 `file` 或 `cached-file`。每轮还会在
`BenchmarkDotNet.Artifacts/issue57-startup-visible-captures/` 写出包含环境、缓存/进程状态和逐样本所有指标的
JSON。第二轮六组原始样本文件为
`embedded-Legacy-21px-inherit-20261203T093602702Z.json`、
`embedded-R8GlyphArray-21px-inherit-20261203T093633440Z.json`、
`file-Legacy-21px-inherit-20261203T093711912Z.json`、
`file-R8GlyphArray-21px-inherit-20261203T093746939Z.json`、
`cached-file-Legacy-21px-inherit-20261203T093824775Z.json`、
`cached-file-R8GlyphArray-21px-inherit-20261203T093857144Z.json`。六组逐样本数据已汇总归档于
`docs/issue57-font-startup-visible-samples-20261203.json`。生成目录不应整体提交。
本轮 inherited captures 的稳定 full-frame hash 为 Legacy
`68832A80675412546B979F47EE042BBE6D764CB7D5C46DCE7A1897A5FE4D0B2D`、R8
`DDDFDB360AEC98557ECAFD85C7C6BC24DC7007E2C8D3DC69D31E56AF587DE131`。

下一项诊断应比较固定 80 字符在 Legacy/R8 的 `TextBuilder` bounds、逐 glyph draw rectangle
与实际采样输出，定位第一个不等价字符/几何，再按根因提出修正并重跑同一对照。后续还需补足冷磁盘、热路径帧成本、多脚本/多字体语料和彩色字形语义及其他目标
renderer；当前这份数据只覆盖 D3D11 与单一 Roboto ASCII workload。
