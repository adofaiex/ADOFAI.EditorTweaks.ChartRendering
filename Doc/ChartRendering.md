# ChartRendering 模块

`src/Features/ChartRendering` 是谱面视频渲染器。它负责把当前游戏内关卡离线导出为视频，核心目标是：

- 不录桌面。
- 默认摄像机模式输出不带屏幕空间 UI 的纯净谱面画面。
- 游戏画面模式按设置的分辨率离屏渲染完整游戏画面，包括额外摄像机、游戏 UI 和编辑器 UI；无法离屏渲染时退回按窗口分辨率截屏。
- 两种模式都不会把 Web 设置页或渲染进度录入成品。
- 支持编辑器自定义谱面、`scnGame` 自定义关卡、官谱和旧官谱场景。
- 成品帧率由设置决定，机器慢只影响等待时间，不影响视频时间轴。
- 音频直接来自 Unity mixer 离线渲染，尽量贴近游戏实际播放结果。

## 文件职责

| 文件 | 职责 |
| --- | --- |
| `ChartRenderSession.cs` | 一次渲染的主协程。负责状态机、阶段切换、结束检测、取消和总调度。 |
| `ChartRenderService.cs` | 唯一任务宿主，管理公共 API、全局互斥、任务状态和进度快照。 |
| `src/Api/Rendering` | 对其他 Mod 开放的请求、任务、结果、错误码和枚举。 |
| `ChartRenderPlaybackController.cs` | 保存/恢复编辑器状态，按整首或片段起点启动官方播放路径，管理 `RDC.auto` 启用时机。 |
| `ChartRenderFramePipeline.cs` | 管理 GPU readback pending 队列、帧 buffer pool、FFmpeg 写入反压。 |
| `ChartRenderMemoryBudget.cs` | 按输出分辨率计算单帧大小、内存预算、GPU pending 上限和 FFmpeg 队列上限。 |
| `ChartRenderProgressModel.cs` | 计算进度、处理速度、ETA、重复帧比例和流畅度提示。 |
| `ChartRenderOptionValues.cs` | 统一管理编码档位、回读格式、预览模式等设置值。 |
| `ChartRenderRange.cs` | 解析整首/选中段落渲染范围，估算片段时长，提供片段结束检测。 |
| `ChartFrameCapture.cs` | 定义统一捕获接口、后端工厂、摄像机捕获和共享 GPU readback 帧。 |
| `ChartOffscreenGameViewCapture.cs` | 游戏画面模式：把所有摄像机和屏幕空间画布临时重定向到离屏纹理，按设置的分辨率捕获完整画面。 |
| `ChartGameViewFrameCapture.cs` | 游戏画面模式的退回方案：在帧末按当前游戏分辨率截取最终画面并异步读回。 |
| `ChartUnityAudioCapture.cs` | 使用 Unity `AudioRenderer` 离线捕获音频并写成 float32 WAV。 |
| `FfmpegEncoder.cs` | FFmpeg rawvideo pipe、GPU/CPU 编码选择、视频完成、音频 mux。 |
| `ChartRenderVisualClock.cs` | 强制视觉时间轴，Patch conductor 的 `songposition_minusi` 读写。 |
| `ChartRenderCompatibility.cs` | 可选的第三方按键显示渲染时钟适配；处理 JRP，并驱动 JKV、Quartz 适配器。 |
| `ChartRenderJkvAdapter.cs` | JipperKeyViewer 的时钟适配。 |
| `ChartRenderQuartzAdapter.cs` | Quartz 按键显示的时钟适配。 |
| `ChartRenderContinuousClock.cs` | 把一个真实时钟映射到渲染时间轴，并在渲染结束时连续交接。 |
| `ChartRenderAutoPlayer.cs` | 渲染期间自动补打砖块，并 suppress 异步输入角度修正。 |
| `ChartRenderAudioPatches.cs` | 屏蔽界面音效进入成品音频。 |
| `ChartRenderJudgmentPatches.cs` | 根据设置隐藏或显示判定文字。 |
| `ChartRenderDiagnostics.cs` | 每次渲染写一份 `Workspace\Logs\render_时间.log`（保留最近 10 份），记录渲染前后内存占用，以及球抽搐、跳块、失败、FFmpeg 等诊断信息。 |
| `ChartRenderPaths.cs` | FFmpeg 路径、工作区路径、导出路径、文件名清理。 |
| `ChartRenderResult.cs` | 渲染结果 DTO。 |

## 入口

所有入口统一通过公共 `ChartRenderApi` 启动：

```text
ChartRenderApi.Start(request)
    -> ChartRenderService
    -> ChartRenderSession
```

Web 设置页只负责从当前用户设置创建请求，不直接持有 `ChartRenderSession`。公共接口和调用示例见 [Api/ChartRendering.md](Api/ChartRendering.md)。

渲染是否可用由 PatchManager 状态、`ChartRenderSession.IsPlayableLevelLoaded()` 和 `HasRenderableAudio()` 共同判断。

编辑器环境：

- `ADOBase.editor != null`
- `editor.customLevel != null`
- `editor.customLevel.levelData != null`
- `editor.floors.Count > 1`

非编辑器环境：

- `ADOBase.controller != null`
- `ADOBase.controller.gameworld == true`
- `ADOBase.lm.listFloors.Count > 1`
- 如果 `ADOBase.customLevel != null`，则要求它不在 loading 且有 `levelData`。

这个判断允许官谱直场景，因为官谱可能没有 `ADOBase.customLevel`，但仍有 `scrController`、`scrLevelMaker` 和 floors。

## 主流程

`ChartRenderSession.Run()` 的顺序：

1. 设置 `IsActive = true` 和 `IsRendering = true`。
2. `TryPrepare()`：
   - 补全设置默认值。
   - 创建 workspace 和 export 目录。
   - 清空并重建 `CurrentRender`。
   - 设置 `temp_video.mp4`、`audio.wav`、最终输出路径。
   - 开启 `ChartRenderDiagnostics.BeginRender(workspace)`，日志写入 `Workspace\Logs\`，不随 `CurrentRender` 删除。
   - 根据设置解析渲染范围：整首谱面，或编辑器当前选中的连续砖块段落。
3. `TryStartPlayback()`：
   - `ChartRenderPlaybackController` 保存旧状态。
   - 设置 `Time.captureFramerate` 为目标 FPS。
   - `QualitySettings.vSyncCount = 0`。
   - `Application.targetFrameRate = max(1000, fps * 4)`。
   - 编辑器走 `StartEditorPlayback()`，整首从第 0 块开始，片段从选中段落起点开始。
   - 非编辑器走 `StartGameScenePlayback()`。
4. 等待播放 schedule：
   - conductor 已存在。
   - `hasSongStarted` 为 true，或 controller state 是 `Countdown` / `PlayerControl`。
5. `BeginForcedVisualClock()`：
   - 记录当前 `songposition_minusi` 作为视觉锚点。
   - 记录 pitch、addoffset、当前 input offset 到日志。
6. 初始化：
   - 估算总时长。
   - 创建 `ChartRenderMemoryBudget`。
   - 创建 `ChartRenderFramePipeline`。
   - 根据已锁定的画面捕获方式创建摄像机或游戏画面后端。
   - 创建并启动 `ChartUnityAudioCapture`。
   - 创建 `FfmpegEncoder` 并 `BeginVideo()`。
7. 主循环：
   - 等 GPU readback 队列有空位。
   - `yield return new WaitForEndOfFrame()`。
   - `audioCapture.CaptureFrame()`。
   - `frameCapture.RequestFrame(requestedFrames)`。
   - `SetForcedFrameTime(requestedFrames + 1)`。
   - `ChartRenderFramePipeline.DrainReadyFrames(encoder)`。
   - 检测关卡结束并切换到尾巴帧数。
8. Drain 剩余 GPU 帧。
9. 完成音频、恢复状态。
10. 后台线程执行 `encoder.CompleteVideo()`。
11. 后台线程执行 `encoder.MuxAudioFile(capturedAudioPath)`。
12. 成功后保留临时目录，失败或取消时按路径删除。
13. `Finish()` 清理 `IsRendering`、视觉时钟、诊断日志并回调 UI。

## 渲染范围

默认渲染整首谱面，保持最稳定的第 0 格启动路径。

开启 `ChartRenderUseSelectedRange` 后，只在编辑器中生效。使用方式：

- 在编辑器里框选至少两个连续砖块。
- 渲染器读取选中范围的最小 `seqID` 和最大 `seqID`。
- 官方播放路径从最小 `seqID` 开始。
- 启动后先等待官方 checkpoint 从 `States.Checkpoint` 切入 `States.PlayerControl`，再开始捕获画面和音频。
- 当 controller、当前 floor 或玩家 floor 到达最大 `seqID` 后立即停止，不使用 `ChartRenderCompletionTailSeconds`。

片段渲染的关键保护是 `ChartRenderSession.AutoPlaybackEndFloor`。`ChartRenderAutoPlayer` 在命中前会检查 `current.nextfloor.seqID`，超过片段终点就不再补打。`scrPlayer.Hit` 也会阻止任何越过片段终点的命中。这样尾巴录制期间不会继续打到选区后面的砖块。

不能在 `States.Checkpoint` 阶段立刻开始捕获。官方 checkpoint 会把音乐音量设为 0，并在接近 checkpoint 地板时淡入；如果此时开始录制，成品会出现球停在起点、音频从小到大、视频时长超过选区的问题。

片段输出文件名会追加范围后缀，例如：

```text
SongName_f32-f64_yyyyMMdd_HHmmss.mp4
```

## 播放启动策略

### 编辑器

`StartEditorPlayback()` 使用官方编辑器播放路径。整首渲染时起点是第 0 块，片段渲染时起点是选中段落的第一个砖块：

```text
editor.SelectFloor(editor.floors[startFloor], cameraJump: false)
GCS.checkpointNum = startFloor
RDC.auto = false
editor.Play()
RDC.auto = false
```

先 `RDC.auto = false` 是为了让官方 `editor.Play()` 按正常路径初始化。真正的 `RDC.auto = true` 要等 `BeginForcedVisualClock()` 锚定视觉时钟后才开启，同时设置 `ChartRenderSession.IsAutoPlaybackReady = true`。这是防止开局跳砖块和一帧追打一串砖块的关键保护。

### 游戏 / 官谱 / scnGame

`StartGameScenePlayback()` 会记录场景信息到日志：

```text
scene=<ADOBase.sceneName> level=<controller.levelName> scnGame=<ADOBase.customLevel != null> state=<controller.state>
```

如果播放已经 schedule，就直接捕获当前时间线。否则：

- `GCS.checkpointNum = 0`
- `AbortWaitingForStartCoroutine(controller)`：通过私有字段 `waitForStartCoCallCount` 让等待开始协程失效。
- 隐藏 Press To Start。
- 显示 Get Ready。
- `ADOBase.conductor.Rewind()`
- `ADOBase.conductor.Start()`
- `controller.Start_Rewind(checkpoint)`
- 自定义 `scnGame` 再调用 `FinishCustomLevelLoading(checkpoint)`

官谱旧场景的关键是不要依赖 `ADOBase.customLevel`，而是依赖已有 controller 和 floors。

## 定帧与视觉时钟

只设置 `Time.captureFramerate` 不够。新版游戏的 conductor、输入校准、异步输入角度修正仍可能影响视觉结果，造成：

- 视觉和音频有很小相位差。
- 球在某些砖块突然抽搐。
- 自动播放一次追过多个砖块。

当前定帧设计：

```text
forcedSongPosition = startSongPosition + simulationStep / simulationFps * song.pitch
```

高精度模拟（实验性）默认关闭，此时内部帧率等于输出帧率。开启后每个模拟步都更新音频和按键时钟，每 `simulationFps / outputFps` 步输出一帧，进度、片尾和编码仍以输出帧计算。开启后会显著增加渲染时间。

实现在 `ChartRenderFrameClock`。**不要改成直接用已捕获的音频长度**：离线音频按整个 DSP 缓冲到达，长度是一跳一跳的（48 kHz、256 采样、60 FPS 时每帧 16 ms，每秒有 7～8 帧是 21.3 ms）。1.1.4 及以前就是这么做的，球跟着歌曲位置走、镜头跟着 `Time.deltaTime` 走，球会相对画面忽快忽慢（“球飘”）。

已捕获的音频只用来校验同步：正常渲染时两者相差不超过一个缓冲；超过 1.5 个缓冲说明丢了音频或音频来晚了，时钟会移到音频位置，并且只等待、不倒退。日志里的 `clockResyncs` 是校正过的帧数，正常应为 0。回归检查：`scripts/Test-FrameClock.ps1`。

**收尾检查（60 FPS 输出）**：`requestedFrames` 只在一个输出区间的所有模拟步完成后增加。调用方请求结束和谱面结束都在该边界确定片尾帧数。最后一个区间必须完整采集，不能在取出最后一张画面后就结束。以下为 48 kHz、64 采样缓冲的内测记录（调用方请求结束，含 900 帧片尾）：

| 内部 FPS | simulationSteps | videoFrames | audioSeconds | videoSeconds |
|---:|---:|---:|---:|---:|
| 240 | 52,992 | 13,248 | 220.800000 | 220.800000 |
| 480 | 105,992 | 13,249 | 220.816000 | 220.816667 |

取消与请求正常结束不同：可在任意模拟步中止，不补齐当前区间，也不合成成片。复测时在 4 倍或 8 倍模拟的采集中途取消，检查 `cancelRequested=True`、任务状态为 `Canceled`、未进入 `Muxing captured audio`，再启动一次渲染确认已释放资源。

离屏捕获遇到 `SetFrameRate` 时，在第一台专用 UI 相机绘制前缓存或还原谱面底图，每个模拟步都跟踪游戏的刷新事件。按键显示等画布照常叠加。最终屏幕模式由游戏处理限帧；只有不含 UI 的纯摄像机模式可以重复整帧。

`startSongPosition` 必须在播放 schedule 后读取，因为此时官方 countdown、起点和场景初始化已经完成。

Patch 点：

- `scrConductor.set_songposition_minusi` Prefix：
  - 如果 `ChartRenderVisualClock.TryGetSongPosition()` 成功，把 setter 的 `value` 替换成 forced song position。
- `scrConductor.get_calibration_i` Prefix：
  - 渲染期间直接 `__result = 0f` 并 `return false`。

为什么要去掉 `calibration_i`：

- 玩家输入偏移是为了游玩手感，不应该把离线视频画面再整体挪一个相位。
- 音频来自 Unity mixer 的离线输出，不需要靠输入偏移修正。
- 之前视觉起点和音频起点很小相位差就是由这里暴露出来的。

### 游戏里用真实时钟的效果

`Time.captureFramerate` 只让 `Time.time` / `Time.deltaTime` 按视频帧前进，`Time.unscaledTime` / `unscaledDeltaTime` 仍跟真实时钟走。`ChartRenderUnscaledTimePatch` 把下面这些游戏类里对它们的读取换成渲染时钟（渲染外返回 Unity 原值）：

| 类 | 效果 |
|---|---|
| `PlanetSprite` | 星球表面自转 |
| `PlanetRenderer` | 彩虹星球、Miss 闪光 |
| `Hitstop` / `Kickback` | 打击停顿、镜头后坐 |
| `LetterMovement` | 文字装饰的波浪和抖动 |
| `scrCountdown` | 快速起飞时 “Go!” 文字停留的时间（1.1.3） |
| `scrDecoration` | 装饰 hitbox 的重复触发间隔（1.1.3） |

故意不改的：conductor 和输入相关的真实时间（`scrConductor`、`scrPlayer`）、只在菜单 / 暂停 / 选关 / 编辑器里出现的效果。谱面事件（移动镜头、移动轨道、屏幕震动 `ffxShakeScreenPlus` 等）用的是 DOTween 默认的缩放时间，本来就跟视频走。

检查方法：用 `ilspycmd` 把 `Assembly-CSharp.dll` 反编译到临时目录，搜 `Time.unscaledTime`、`unscaledDeltaTime`、`realtimeSinceStartup` 和 `SetUpdate(isIndependentUpdate: true)`，看哪些类会出现在谱面播放画面里。

### 游戏画面捕获后端

游戏画面模式有两种捕获后端，可在设置页选择：

- `offscreen`（默认）：`ChartOffscreenGameViewCapture`，按设置分辨率离屏合成世界摄像机和屏幕空间 UI，支持高于窗口的 2K/4K 输出。
- `screen`：`ChartGameViewFrameCapture`，使用 `ScreenCapture.CaptureScreenshotIntoRenderTexture` 捕获最终屏幕，兼容性更好，但输出分辨率跟随游戏窗口。JRP 雨键等动态叠加层在当前离屏 UI 合成路径中不可见时，可用此后端对照和回退。

### 第三方按键显示的时钟适配

`ChartRenderCompatibility` 是独立于游戏补丁组的可选兼容层，只在游戏画面模式渲染时启用。目前适配 JipperResourcePack KeyViewer：

- Jipper 的雨键和 KPS 使用 `Stopwatch`，离线渲染时会按真实时间而不是视频时间移动。
- 渲染时钟直接取 `requestedFrameIndex / ChartRenderFps`，不依赖实际编码耗时，也不重复累计 `Time.captureDeltaTime`。
- 只 transpile `RainManager.Update` 和 `KeyViewerUpdater.Update` 里的 `CurrentTicks` 读取，并在 `Work` 消费按下/松开时间戳时换成同一个渲染时钟。
- 同一输出帧内完成的按下/松开不能都直接取帧时间，否则 `RawRain.FinalSizeY=0`，雨段会永久不可见。适配器记录原始按下时间，同帧松开时保留原始按压时长并限制在一帧以内；原始边沿时间完全相同时给一个输出帧，确保快速点击至少可见一次。跨帧事件仍按视频帧计时。
- 不 Patch `ToStopwatchTicks`，避免输入线程的 `_eventOffsetTicks` 混入视频时间；不全局 Patch `Stopwatch`，也不伪造键盘输入。
- JRP 由 JALib 异步启用，可能在渲染中途才出现。离屏渲染期间每 30 帧检查一次 JRP 的雨条池，发现没准备过的池（晚加载，或 JRP 重建了按键）就临时把画布切回 Overlay，销毁池里的雨条并重新预创建（日志 `JRP_LATE_PREWARM`）。当时还在屏幕上的雨条之后会回到池里，而池是后进先出，会被优先复用，所以 5 秒和 15 秒后对同一批池再重建一次（`JRP_LATE_REPURGE`）。只在 JRP 程序集里查找类型，没装 JRP 时几乎没有开销。
- 查找 JRP 类型时按程序集名**前缀**匹配：JALib 会把部分 Mod 重新生成为缓存程序集（`JipperResourcePack` → `JipperResourcePack-JAMod`）再加载，精确匹配会找不到正在运行的 KeyViewer，预创建和晚重建都会静默跳过，雨条就只在离屏画布下新建而不可见。两个程序集都在时，优先选拥有活动 `KeyViewer.Instance` 的那个。
- 雨条池的初始大小按雨条存活时间计算（`rainHeight × 0.3 / rainSpeed` 秒，按每池 60 次/秒的保守上限估算，每池 32–96 条，残影为其一半）。渲染中每帧检查池余量（普通 < 8、残影 < 4），不足时临时切回 Overlay 补一批（`JRP_POOL_TOPUP`，每池每次渲染最多补 4 次）；如果画布无法还原成 Overlay 就跳过，绝不在离屏画布下新建。渲染结束时日志里的 `rainPoolAllocations` 必须为 0，非 0 说明有雨条是在离屏画布下新建的、会一直不可见。
- 渲染结束时不能直接跳回真实 `Stopwatch`：视频时长和实际渲染耗时不同，会让已有雨段/KPS 时间戳突然倒退或前进。当前实现记录连续交接点，渲染后从该点按真实时间速度继续；正常输入事件只加固定偏移，保留原来的相对时间。下一次渲染也从同一连续时间轴开始。
- 同时支持 `long` 和 `ulong` 版本的 `CurrentTicks`。适配器失败会整体回滚并继续普通渲染，停用 Mod 时会移除兼容补丁。
- `ChartRenderCompatKeyViewers` 默认开启，可在设置页关闭。摄像机模式不包含 KeyViewer 画布，因此不会启用此适配器。

其他按键显示 Mod 不应直接复用 Jipper 的私有方法补丁；应根据它实际使用的时间源和输入路径添加独立的小适配器。三个适配器各自失败、各自回滚，互不影响，也不影响渲染本身。

#### JipperKeyViewer（JKV）

- JKV 的雨键、按键缩放、计数器弹跳和 KPS 使用 `Time.unscaledTime`、`Time.unscaledDeltaTime` 和 `Stopwatch`。按键输入由 JKV 自己的回放垫片（`KeySource`）提供，Creplay 会驱动它，所以只需要适配时钟，不处理输入。
- 1.7.2 和 master 的调用点不同，所以不按方法名写死：扫描 JKV 程序集里 `JipperKeyViewer.KeyViewer` 命名空间的类型（排除 `.Editor`，包括编译器生成的迭代器类），找出读取上述时钟的方法，只替换这些读取。任一方法补丁失败就整体回滚。
- `unscaledTime` 和每个 `Stopwatch` 实例各用一个 `ChartRenderContinuousClock`：渲染中按视频时间前进，渲染结束后从结束点按真实速度继续。`unscaledDeltaTime` 渲染中返回 `1 / fps`（渲染时 `Time.captureFramerate = fps`，每个 Unity 帧正好一个视频帧）。
- 不修改 `Time.realtimeSinceStartup`（JKV 只用它做图片加载节流）。

#### Quartz（UMM 版，v2.1.1 / v3）

- Quartz 按键显示的所有时间（雨键、过渡、计数、图表、JS 面板、输入时间戳）都来自内部的 `KvClock.Now`。Quartz 自带 `KvClock.SetExternal(Func<double>)` / `ClearExternal()`，切换时会自动重新对齐，不会跳变。
- 适配器渲染开始时调用 `SetExternal(视频秒数)`，结束时调用 `ClearExternal()`，不使用 Harmony。
- 不调用公开的 `KvExternalDriver.Begin`：它会同时屏蔽真实按键、改用驱动注入的按键，而 AETC 拿不到按键码。按键仍按 Quartz 原来的方式进入。
- 如果有其他回放渲染器正在使用 `KvExternalDriver`，适配器不接管，也不在结束时清掉别人的时钟。
- Quartz 的模块是异步加载的；渲染开始时没找到，会每 60 帧重试一次。只在名字以 `Quartz` 开头的程序集里找，不用 `AccessTools.TypeByName`（找不到时会扫描所有程序集的所有类型，太慢）。
- Quartz 在游戏窗口失去焦点时会丢弃按下事件（`KvInputQueue.Push`）。从网页开始渲染、或渲染时切换窗口都会让游戏失去焦点，所以接管时钟期间用一个前缀补丁让公开的 `KvInputQueue.SetFocused` 始终收到 `true`；补丁失败时只记日志，时钟照常。
- 如果上一次渲染没走到 `End` 仍持有时钟，下次 `Begin` 会先释放再重新接管，避免 Quartz 时间倒退。

## 自动打击与防球抽搐

`ChartRenderAutoPlayer.CatchUp()` 在 `scrConductor.Update` Postfix 中执行。

判断条件：

- 正在渲染。
- 自动播放已经允许，`ChartRenderSession.IsAutoPlaybackReady == true`。
- 视觉时钟活跃。
- controller 不为空。
- controller 没暂停。
- state 是 `PlayerControl`。
- playerManager 存在。

对每个 active player：

1. 读取当前 floor 和 nextfloor。
2. 刷新 chosen planet 角度。
3. 如果 `conductor.songposition_minusi + tolerance >= nextfloor.entryTime`，就应该命中。
4. 调用 `HitPerfect()`。

`HitPerfect()` 做：

- 暂时设置 `RDC.auto = true`。
- `controller.responsive = true`。
- 清理 paused、multipress penalty、multipress first press。
- 清空 `player.keyTimes`。
- 非 midspin 时把 planet `angle` 和 `cachedAngle` 对齐到 `targetExitAngle`。
- hold tile 先调用 `holdRenderer.Hit()`。
- 调用 `player.Hit(isAuto: true)`。
- finally 恢复旧的 `RDC.auto`。

防线：

- `MaxHitsPerFrame = 16`，防止异常情况下无限追块。
- 每次失败、跳块、达到 guard 都写入 `render.log`。
- 片段渲染时，Patch `scrPlayer.Hit` 阻止任何命中越过选中段落终点。
- Patch `AsyncInputUtils.AdjustAngle(scrPlayer, ulong)`：渲染时直接跳过，并记录 suppressed 次数。

如果球又抽搐，优先看 `Workspace\Logs\` 里最新的 `render_*.log`：

- `AUTO_HIT ... FLOOR_JUMP`
- `AUTO_HIT_GUARD_REACHED`
- `PLAYER_FAILED`
- `SONG_MOVED_BACKWARD`
- 最后一行 diagnostics summary 的 `failedAutoHits` 和 `floorJumps`

## 画面捕获

渲染会话创建时会锁定 `ChartRenderCaptureSource`，渲染途中修改设置只影响下一次任务。当前有两条画面管线：

| 对比项 | 摄像机渲染 | 游戏画面渲染 |
| --- | --- | --- |
| 实现类 | `ChartCameraFrameCapture` | `ChartGameViewFrameCapture` |
| Unity 画面来源 | `Bgcamstatic`、`BGcam`、`camobj` 三台官方摄像机 | 帧末已经合成完成的最终游戏画面 |
| 捕获 API | `Camera.targetTexture` | `ScreenCapture.CaptureScreenshotIntoRenderTexture` |
| RenderTexture | 用户设置的宽高、24-bit depth、`ARGB32` | `Screen.width × Screen.height`、无 depth、`ARGB32` |
| 是否包含 Screen Space UI | 否 | 是 |
| 是否包含额外摄像机 | 只包含接入的官方三摄像机链 | 包含最终屏幕上实际可见的摄像机结果 |
| 是否包含编辑器/游戏 UI | 否 | 是 |
| 是否支持独立输出分辨率 | 是 | 否，输出跟随当前游戏分辨率 |
| 预览模式 | 支持 Overlaycam + quad 预览 | 不启用，避免画面递归 |
| 原始帧方向 | 需要一次 `vflip` | 不需要 `vflip` |
| 主要用途 | 普通谱面、干净画面、2K/4K/自定义尺寸 | 特殊摄像机、屏幕空间 UI、最终屏幕效果兼容 |

### 两条管线共用的技术栈

两种模式只替换“从哪里取得一帧画面”，时间轴、音频和编码部分保持一致：

```text
ChartRenderSession 主线程协程
    -> Time.captureFramerate 固定输出时间步长
    -> ChartRenderVisualClock 固定当前谱面视觉时间
    -> ChartRenderAutoPlayer 补打当前帧应命中的砖块
    -> WaitForEndOfFrame 等待本帧所有正常渲染完成
    -> AudioRenderer.Render() 捕获本帧最终混音
    -> IChartFrameCapture.RequestFrame()
    -> AsyncGPUReadback.Request()
    -> ChartPendingFrame
    -> ChartRenderFramePipeline 排序、复用 buffer、处理反压
    -> FfmpegEncoder stdin raw RGBA/BGRA
    -> H.264 临时视频

AudioRenderer 捕获结果
    -> float32 WAV

临时 H.264 视频 + float32 WAV
    -> FFmpeg 合成为最终文件
```

共同使用的主要技术：

- Unity 协程和 `WaitForEndOfFrame`：保证捕获发生在正确的帧阶段。
- `Time.captureFramerate`：把游戏逻辑推进固定到用户选择的输出 FPS。
- Harmony Patch：固定 conductor 视觉时间、自动打击、保护片段终点并排除界面音。
- `RenderTextureFormat.ARGB32`：两个后端统一使用 8-bit 四通道画面目标。
- `AsyncGPUReadback`：避免使用同步 `ReadPixels` 阻塞 GPU/CPU。
- `TextureFormat.RGBA32` 或实验性 `BGRA32`：作为 FFmpeg rawvideo 输入格式。
- `ChartRenderMemoryBudget`：根据实际输出宽高限制 GPU pending 数和编码队列容量。
- 数组池与有界队列：复用单帧大数组，并在编码跟不上时对渲染协程施加反压。
- Unity `AudioRenderer`：按相同固定帧时钟捕获游戏最终混音。
- FFmpeg：接收 rawvideo、按所选编码格式编码，并与 WAV 合成为 MP4、MKV 或 MOV。

`IChartFrameCapture` 只暴露当前后端真实的 `Width`、`Height`、`PixelFormatName`、`RequiresVerticalFlip` 和 `RequestFrame()`。`ChartRenderSession` 必须在后端创建完成后，使用这些真实尺寸创建内存预算与 FFmpeg，而不是继续使用设置中的摄像机宽高。这样游戏画面模式退回截屏时，才能完整遵守当前窗口尺寸。

### 摄像机渲染

摄像机模式是默认值。`ChartCameraFrameCapture` 不自己新建摄像机，而是使用官方 `scrCamera.instance`：

- `Bgcamstatic`
- `BGcam`
- `camobj`

它记录每台当前相机原来的 target（`originalTargets`），然后把三台相机都指向同一个 `RenderTexture(width, height, 24, ARGB32)`。这里的 `width` 和 `height` 来自 `ChartRenderWidth`、`ChartRenderHeight`，并不依赖 `Screen.width` 和 `Screen.height`。

编辑器开始播放后会加载 `scnGame`，`scnGame.Play()` 会调用 `scrCamera.SetupRTCam(true)` 把这几台相机切到游戏自己的 RenderTexture。因此 `RequestFrame` 每帧检查 `scrCamera.instance` 的相机是否变化：变化时恢复旧相机的 target、绑定新相机并重新指向捕获纹理，场景切换（日志里的 `Camera capture rebound after a scene change.`）后不会再冻结在旧画面。

为什么使用官方相机链：

- 官谱和旧官谱场景的摄像机层级不一定和自定义谱一致。
- 背景、滤镜、视频背景、overlay quad 都由官方 `scrCamera` 管。
- 自建相机容易漏掉后处理或 depth 顺序。

为什么摄像机模式能够超出游戏窗口分辨率：

- `Camera.targetTexture` 让三台摄像机直接重新光栅化到指定大小的离屏纹理。
- 例如游戏窗口是 `1280×720`，捕获纹理仍可以创建为 `3840×2160`。
- 摄像机投影、装饰、背景和支持该相机链的后处理会按 4K 目标重新采样，因此这是真正按更高像素数渲染，不是把 720p 图片放大。
- 代价是显存、GPU 回读、内存和 rawvideo 带宽都按像素数增加；4K 单帧 RGBA 约 31.6 MiB。

该能力只覆盖被三台摄像机绘制到目标纹理的内容。Screen Space Overlay UI、未接入这条相机链的额外摄像机，以及只在最终屏幕合成阶段出现的效果不会自动进入捕获纹理。

读回默认：

```text
AsyncGPUReadback.Request(captureTarget, 0, TextureFormat.RGBA32)
```

高级设置可以切到实验性的 `TextureFormat.BGRA32`。如果当前 Unity runtime 不支持 BGRA，会记录日志并回退 RGBA。

完成后 `request.GetData<byte>()` copy 到复用的 byte[]，交给 `ChartRenderFramePipeline` 再写入 FFmpeg writer。

摄像机 RenderTexture 的回读原点与 FFmpeg 期待的行顺序相反，所以 `RequiresVerticalFlip = true`。编码过滤链使用：

```text
vflip,pad=ceil(iw/2)*2:ceil(ih/2)*2
```

`vflip` 只执行一次，`pad` 只在宽高为奇数时补齐 H.264/yuv420p 需要的偶数尺寸。

### 游戏画面渲染

从 CheryTools AET Recorder（sui）移植。游戏画面模式默认使用离屏渲染（`ChartOffscreenGameViewCapture`），按设置里的宽高输出，可以超过显示器分辨率（例如 2K 屏输出 4K）：

- 官方摄像机链 `Bgcamstatic`、`BGcam`、`camobj`，以及其他所有直接画到屏幕的已启用摄像机，`targetTexture` 临时改为离屏捕获纹理。RT 摄像机模式下负责把 `camRT` 显示到屏幕的 `Overlaycam` 被跳过，因为摄像机链已经直接画进捕获纹理。
- Screen Space - Overlay 画布临时改为 Screen Space - Camera，挂到专用的 UI 摄像机上，同样画进捕获纹理；`scaleFactor` 乘以 `min(输出宽/屏幕宽, 输出高/屏幕高)`，使布局与屏幕上一致。CanvasScaler 在此期间暂停，避免它按离屏纹理重新计算缩放。
- 已绑定到不可见摄像机（未启用或画到自己纹理）的 Screen Space - Camera 画布不接管，否则会把游戏里本来看不到的内容（例如编辑器工坊缩略图摄像机上的 Neo Cosmos 标志）带进视频。World Space 画布由已重定向的世界摄像机自然画出。
- 每帧 `LateUpdate` 重新扫描一次，渲染中途出现的摄像机和画布从出现的那一帧起就被捕获。
- 屏幕上显示捕获纹理的带黑边预览（预览模式为极简时只显示黑屏）。若同时安装了 CheryTools，它的面板画布不会被录进视频。
- 结束时全部还原。捕获纹理是 RenderTexture，回读需要 FFmpeg `vflip`。

退回截屏（`ChartGameViewFrameCapture`）的情况：

- 设置的宽高不可用（小于 16、超过 7680×4320 或为奇数）。API 调用方（如 Creplay）以前在游戏画面模式下不需要传宽高，可能传 0x0，这时按原方式截屏。
- 创建离屏渲染时出错。

截屏方式在 `WaitForEndOfFrame` 后执行 `ScreenCapture.CaptureScreenshotIntoRenderTexture`，尺寸固定为开始渲染时的 `Screen.width × Screen.height`，回读方向已与视频一致，不应用 `vflip`。渲染期间如果窗口尺寸改变，会立即终止任务并走统一清理流程。

已知局限：离屏渲染是逐个接管摄像机和画布，不再是对屏幕最终画面的“所见即所得”截取。宽高比与窗口不同时，界面元素的位置可能与游戏中略有差异；某些特殊谱面如果有本方案没覆盖到的自定义画面合成，可能在视频中缺失。遇到这种情况请在 `render_*.log` 中查看 `Offscreen capture redirected camera` 和 `Offscreen capture took canvas` 记录，确认接管了哪些摄像机和画布。

## 内存预算与队列

渲染瓶颈主要来自 GPU readback、CPU 拷贝、raw frame pipe 和编码器吞吐。不能让队列按固定帧数无限堆，所以现在按分辨率计算预算：

| 分辨率级别 | 单帧 RGBA 估算 | 默认缓存预算 | GPU readback pending |
| --- | ---: | ---: | ---: |
| 1080p | 约 7.9 MiB | 384 MiB | 最多 8 帧 |
| 1440p | 约 14.1 MiB | 512 MiB | 最多 6 帧 |
| 4K | 约 31.6 MiB | 512 MiB | 最多 4 帧 |
| 8K | 约 126.6 MiB | 768 MiB | 最多 2 帧 |

FFmpeg 写入队列也按 `width * height * 4` 换算最大缓存帧数。队列满时会阻塞渲染推进，输出时间轴不变，只是等待更久。

注意：

- FFmpeg 只为摄像机模式应用 `vflip`；游戏画面模式保持原方向。
- Dispose 必须恢复所有 targetTexture、quad texture 和 active 状态。

## 音频捕获

`ChartUnityAudioCapture` 使用 Unity `AudioRenderer`：

1. `Begin()`：
   - 创建 WAV 文件。
   - 写 placeholder WAV header。
   - `AudioRenderer.Start()`。
2. 每帧 `CaptureFrame()`：
   - `AudioRenderer.GetSampleCountForCaptureFrame()`。
   - 按 speaker mode 推导 channel count。
   - `AudioRenderer.Render(samples)`。
   - 写 float32 PCM 数据。
   - 连续 1 秒没有样本时自动重启一次 `AudioRenderer`；恢复后仍连续 5 秒不可用才终止，避免生成全程静音视频。
3. `Complete()`：
   - 回到文件头重写 RIFF/WAVE header。
4. `Dispose()`：
   - `AudioRenderer.Stop()`。
   - 释放 NativeArray 和 stream。

这个方式的优点：

- 不需要手工混合歌曲、打拍音、hold 音效、PlaySound。
- pitch、音量、mixer、游戏实际播放时序都由 Unity 负责。
- 帧率上限 = 采样率 ÷ DSP 缓冲，因为每帧至少要够一个缓冲（48 kHz：256 → 187，128 → 375，64 → 750；输出最高 240，内部模拟最高 960，均受音频上限约束）。渲染只会把大于 256 的缓冲临时降到 256，不会为高帧率再往下降，因为 `AudioSettings.Reset` 会丢掉其他 Mod 加载的音效。需要 240 FPS 的玩家自己在游戏设置里把“音频缓存长度”调到 128 或 64。
- 音频容错按秒换算为当前模拟步数，120 FPS 不会再因为固定 30 帧仅得到 0.25 秒恢复时间。

Patch `scrSfx.PlaySfx(... InterfaceParent ...)` 的原因：

- UMM 点击、菜单、界面音也在 Unity mixer 里。
- 渲染成品不应该包含这些声音。
- 只屏蔽 `MixerGroup.InterfaceParent`，谱面音效不屏蔽。

## FFmpeg

自带的是 gyan.dev 的 **9.0.2 full build**（`ffmpeg-release-full.7z`，约 228 MB），不是定制版。它提供 `libsvtav1`、`libvvenc`、`libaom-av1`、`libx264`、`libx265` 等编码器。`scripts/EnsureFfmpeg.ps1` 会用 `curl.exe` 下载、用 Windows 自带的 `tar.exe` 解压 `.7z`，并在发现旧的 essentials 版本时自动替换。

主安装包不再附带 `ffmpeg.exe`。`ChartFfmpegInstaller` 会在第一次渲染前自动下载 AETC 专用的精简构建（约 13 MB），校验固定的 SHA256 后解压到 `ThirdParty/FFmpeg/ffmpeg.exe`：

- 下载源按顺序尝试：ADOFAITools 定制版 → GitHub 定制版 → ADOFAITools 完整版（gyan 9.0.2，约 88 MB）→ GitHub 完整版。每个源都有自己的大小和 SHA256。
- 定制版只保留 AETC 用到的编码器、封装器、滤镜和协议；完整版作为兼容性回退，定制版不可用或某台机器编码异常时可以改用它。
- 下载过程写入设置页状态（`ffmpeg.status` / `progress` / `source`），渲染会话在开始前等待，失败时直接报出原因。设置页同时给出**下载大小和安装后大小**（定制版 13 MB / 44 MB，完整版 84 MB / 217 MB），进度条按实际下载字节走。
- 安装成功后清空编码器的会话内探测缓存，并重新检测，避免把“没有 FFmpeg”时的失败结果当成硬件不可用。
- 完整包（`-Full`）仍自带完整版 `ffmpeg.exe`，不触发下载；离线环境用它。

`FfmpegEncoder` 的视频命令输入默认是 raw RGBA，实验模式可切到 raw BGRA：

```text
-f rawvideo
-pixel_format rgba|bgra
-video_size <width>x<height>
-framerate <fps>
-i -
-an
-vf <camera: vflip,pad | game-view: pad>
<encoder args>
-pix_fmt yuv420p | yuv420p10le | yuv422p10le
temp_video.mp4 | temp_video.mov
```

像素格式按编码器决定：H.264/HEVC/AV1 的 CPU 和 NVENC 使用 `yuv420p`，AMD AMF / Intel QSV 使用 `nv12`，H.266/VVC 使用 `yuv420p10le`（libvvenc 只接受 10-bit 输入），ProRes 使用 `yuv422p10le`。ProRes 的临时文件是 `.mov`，其他编码器是 `.mp4`。

编码档位：

| 档位 | NVENC | x264 回退 | 用途 |
| --- | --- | --- | --- |
| Auto Balanced | `h264_nvenc p4` | `veryfast` | 默认推荐，优先 GPU，兼顾速度和质量。 |
| Fastest | `h264_nvenc p1` | `ultrafast` | 最快出片。 |
| Balanced | `h264_nvenc p4` | `veryfast` | 手动指定均衡。 |
| Quality | `h264_nvenc p6` | `fast` | 更慢，但压缩质量更稳。 |
| CPU Compatibility | 不使用 | `veryfast` | 硬件编码失败或兼容性排查。 |
| Custom | 兼容旧逻辑 | `cpu` / `x264:<preset>` | 高级手动兜底。 |

默认输出仍是 H.264 + yuv420p + AAC + MP4 + faststart，播放器和投稿兼容性主要来自这些封装和格式，而不是 `fast` / `veryfast` 名称本身。

编码格式：

| 格式 | 编码器 | 说明 |
| --- | --- | --- |
| H.264 | `h264_nvenc` / `libx264` | 默认，兼容性最好。 |
| HEVC / H.265 | `hevc_nvenc` / `libx265` | MP4/MOV 中加 `-tag:v hvc1`，苹果设备才能播放。 |
| AV1 | `av1_nvenc`（RTX 40 系或更新）/ `libsvtav1` / `libaom-av1` | full build 自带 `libsvtav1`，没有 AV1 硬件编码时比 `libaom` 快很多。 |
| H.266 / VVC | `libvvenc` | 实验性，不推荐。只有 CPU 编码，1080p60 约每秒数帧；输出 10-bit，MP4/MKV/MOV 都能封装，但大多数播放器、剪辑软件和网站不支持。 |
| ProRes 422 HQ | `prores_aw` | 只输出 MOV，体积很大，适合剪辑。 |

硬件编码器：

| 厂商 | H.264 | HEVC | AV1 |
| --- | --- | --- | --- |
| NVIDIA | `h264_nvenc` | `hevc_nvenc` | `av1_nvenc`（RTX 40 系或更新） |
| AMD | `h264_amf` | `hevc_amf` | `av1_amf`（RDNA 3 或更新） |
| Intel | `h264_qsv` | `hevc_qsv` | `av1_qsv`（Arc 或更新） |

`ChartRenderHardwareEncoder = auto` 时依次尝试 NVENC → AMD AMF → Intel QSV，驱动或硬件不支持时回退 CPU。也可以在设置页或 API 指定 NVIDIA / Intel / AMD；指定的编码器不可用时同样回退 CPU。AMF/QSV 使用 `nv12` 像素格式；`p1`–`p7` 是共享速度档位，AMF/QSV 会换算成各自的预设。

## 码率控制

### 画质档位（1.1.2 起的默认方式）

`ChartRenderQualityTier` 为 `small` / `standard` / `high` 时，按画质编码并设码率上限（OBS 叫 CQVBR）：画面简单时文件小，粒子多的画面也不会超过上限，只是画质略降。`lossless` 不设上限。`custom` 使用下面原来的方式。CBR、ProRes 和自定义编码参数模式不使用档位。

上限（`ChartRenderQualityTiers.CapMbps`）= YouTube 推荐上传码率（SDR，≤30 帧和 48–60 帧两列，60 帧以上按平方根放大）× 档位倍数（1 / 2 / 4）× 编码格式系数（H.264 1、HEVC 0.7、AV1 0.6、H.266 0.5）。标准档 1080p60 = 24 Mbps，4K60 = 120 Mbps，都高于 B 站要求的下限（1080p 6 Mbps、4K 20 Mbps）。

为什么改：1.1.0 / 1.1.1 在码率为 0 时不限码率。用满屏噪点的 1080p60 测试画面实测：x264 CRF 23 不限为 284 Mbps，NVENC 固定 QP 25 为 421 Mbps，SVT-AV1 CRF 34 为 393 Mbps；加上限后都回到上限附近。

各编码器的实现（画质值见 `QualityTable`，是初稿，待用真实谱面校准）：

| 编码器 | 有上限的档位 | 近似无损 |
| --- | --- | --- |
| NVENC H.264 / HEVC / AV1 | `-rc vbr -cq <q> -b:v 0 -maxrate <0.9×上限> -bufsize <2×>` | `-rc constqp -qp <q>`（AV1 为 q×4，0–255 刻度） |
| AMD AMF（按画质） | `-rc qvbr -qvbr_quality_level <q> -b:v <0.6×上限> -maxrate/-bufsize` | `-rc qvbr` |
| AMD AMF（普通码率） | `-rc vbr_peak -b:v <0.6×上限> -maxrate <0.9×上限> -bufsize <2×>` | `-rc vbr_peak -b:v <高质量档上限>` |
| Intel QSV（按画质） | `-global_quality <q> -b:v <0.6×上限> -maxrate/-bufsize`（QVBR） | ICQ |
| Intel QSV（普通码率） | `-b:v <0.6×上限> -maxrate <0.9×上限> -bufsize <2×>` | `-b:v <高质量档上限>` |
| libx264 / libx265 | `-crf <q> -maxrate <0.9×上限> -bufsize <2×>` | `-crf <q>` |
| libsvtav1 | `-crf <q> -svtav1-params mbr=<上限 kbps>` | `-crf <q>` |
| libaom-av1 | `-crf <q> -b:v <0.5×上限>`（libaom 把它当宽松的平均目标） | `-crf <q> -b:v 0` |
| libvvenc | `-b:v <0.6×上限>`（没有带上限的画质模式） | `-qp <q>` |

### AMD / Intel 的码率模式和失败回退

AMF / QSV 的“按画质”模式（有上限时是 QVBR，无上限时是 ICQ / QVBR）在真实硬件上没有完整验证。Intel 的 QVBR 从第 6 代核显（Skylake）才有；第 4 代 HD 4400（驱动停在 2015 年）初始化时不报错，跑几百到几千帧后报 `[h264_qsv] Invalid FrameType:0`，退出码 `-1094995529`（1.1.2 实际诊断包）。

`ChartRenderHardwareFallback` 处理这件事：

- 设置 `ChartRenderHardwareRateMode`：`auto`（默认）/ `quality` / `vbr`。属于本机设置，像诊断模式一样从 `Main.Settings` 复制进渲染设置，不进公共 API、分享码和预设。
- `auto`：这块显卡上“按画质”出过错 → VBR；QSV 且显卡名早于第 6 代 → VBR；否则按画质。第 6 代起的名字是 `HD Graphics 5xx/6xx`（三位数）、`UHD`、`Iris Plus`、`Iris Pro 5xx`、`Iris Xe`、`Arc`；四位数（HD 4400、HD 5500、Iris Pro 5200）、HD 2000–4000、`HD Graphics Family` 和不认识的 Intel 名字都算老的。Unity 只报告它用来渲染的显卡：笔记本上游戏跑在 NVIDIA / AMD 独显时，名字里看不出核显是哪一代，这时保持按画质，出错再靠下面的失败记录降级。
- 渲染中途视频进程出错，且 stderr 最后 12 行里有不含 warning 的 `<编码器> @` 行（`[h264_qsv @`、`[enc:h264_qsv @`、`[vost#0:0/h264_qsv @` 都算；FFmpeg 以 `-loglevel warning` 运行，启动时的编码器警告不能算），同时没有 `No space left` / `Disk full` / `Error writing` / `Broken pipe` 时，按“显卡厂商/名称 + 编码器 + 模式”记进 `ChartRenderHardwareFailures`：按画质失败 → 下次用 VBR；VBR 也失败 → 这个编码器在本机被跳过，自动模式改用下一个或 CPU。错误信息开头会说明原因。
- 恒定比特率或手动码率（模式记为 `bitrate`）出错只提示、不记录：QSV 的 CBR 带 `-low_delay_brc`，老驱动不支持，不能因此把档位的普通码率也一起禁掉。
- 自定义档位、码率填 0（按画质值编码）落到普通码率时，画质值无法生效，平均码率按高质量档上限（和近似无损档的普通码率一样），不会掉到按分辨率自动推荐的较低码率。设置页的“码率模式”只在它起作用时显示（非 CBR，且不是自定义档位手填码率）。
- Unity 拿不到驱动版本，所以失败记录不会随驱动更新自动失效；总览页“重新检测”会清空它。“恢复默认”不清空（它记录的是这台电脑的情况）。
- NVENC 已实测，不参与。

编码器的实际限制取上限的 90%：同一段噪点画面上 NVENC 和 x264 会超出 `-maxrate` 9–10%，取 90% 后实测 x264 23.6 / NVENC 24.2 Mbps（上限 24）。libaom 超得更多，所以只给 50%。AMD / Intel 的参数在真实硬件上还没验证。

档位还决定编码速度（`ChartRenderQualityTiers.HardwarePresetRank` / `CpuPreset`），只在速度设置为“自动”、编码器模式为自动均衡 / 均衡 / CPU 兼容时生效：小文件为 p4 / `veryfast`（偏重速度），标准为 p5 / `veryfast`，高质量和近似无损为 p6 / `faster`（偏重压缩）。实测（RTX，1080p60 细节画面，4 Mbps 上限）NVENC p1 / p4 / p6 / p7 编码速度为 98 / 101 / 97 / 91 fps，几乎一样；但 p1 体积超出约 20%、SSIM 0.712 低于 p4–p7 的 0.722，所以小文件不用 p1。x264 veryfast→faster 约慢 17%、→fast 约慢 45%，所以 CPU 只调一档。SVT-AV1、libaom、VVenC 跟随时保持原来的固定速度。

渲染结束后 `ChartRenderSession.RecordOutputSize` 记录“平均视频码率 / 上限”，按 `编码格式|档位` 保存在 `ChartRenderSizeStats`（和上次的值各取一半），设置页的“通常约”用它估算。

### 自定义（`custom`）

`ChartRenderBitrateMbps = 0` 且关闭恒定比特率时，画质只由 CRF 控制，没有上限。填写非 0 码率时使用 VBR/ABR：

```text
-b:v <target>M -maxrate <target * 1.5>M -bufsize <target * 2>M
```

NVENC 的 VBR 会额外带 `-rc vbr -cq <quality>`。

高级设置里的“恒定比特率（CBR）”打开后，按填写的码率输出；码率为 0 时使用推荐码率，CRF 不再生效。CBR 是按编码器尽力而为，不是逐段完全恒定：

| 编码器 | CBR 实现 |
| --- | --- |
| NVENC H.264 / HEVC / AV1 | `-rc cbr -b:v <target>M -maxrate <target>M -bufsize <buffer>M`，真正 CBR。 |
| AMD AMF H.264 / HEVC / AV1 | `-rc cbr -b:v <target>M -maxrate <target>M -bufsize <buffer>M`。 |
| Intel QSV H.264 / HEVC / AV1 | `-b:v <target>M -maxrate <target>M -bufsize <buffer>M -low_delay_brc 1`。 |
| libx264 / libx265 | `-b:v <target>M -minrate <target>M -maxrate <target>M -bufsize <buffer>M`。MP4 不支持 HRD/filler，不加 `strict-cbr=1`，属于受 VBV 限制的近似 CBR。 |
| libsvtav1 | `-svtav1-params rc=2:pred-struct=1` 加目标码率；CBR 需要低延迟模式，压缩效率会下降。 |
| libaom-av1 | `-b:v <target>M -minrate <target>M -maxrate <target>M -bufsize <buffer>M`。 |
| libvvenc | FFmpeg 只暴露 VBR/ABR，没有 CBR，自动退回 VBR 并在日志里说明。 |
| ProRes | 不适用，码率由 profile 决定，忽略 CBR。 |

60fps 常见推荐码率：

| 分辨率 | 推荐码率 |
| --- | ---: |
| 1080p | 20 Mbps |
| 2K / 1440p | 35 Mbps |
| 4K | 60 Mbps |

码率限制会明显降低 4K 文件体积，也能避免播放器遇到过高瞬时码率时卡顿。代价是极复杂画面在低码率下会更容易出现压缩痕迹。

音频 mux：

```text
-i temp_video.mp4
-i audio.wav
-map 0:v:0
-map 1:a:0
-c:v copy
-c:a aac
-b:a 320k
-ac 2
-movflags +faststart
final.mp4
```

如果高级设置里的音频同步偏移不为 0，mux 阶段会给音频输入加输入参数（不再用滤镜）：

- 正数：音频提前。用 `-ss <seconds>` 加在音频 `-i` 前面，跳过音频开头并让时间戳从 0 开始。
- 负数：音频延后。用 `-itsoffset <seconds>` 加在音频 `-i` 前面，把音频时间戳整体推后。

不要改回 `adelay` / `asetpts` / `atrim` 滤镜：默认自动下载的精简版 FFmpeg（AETC N-129000）只有 30 个滤镜，这三个都不在里面，1.1.3 的负偏移失败（exit code -22）就是它导致的。`-ss` / `-itsoffset` 是核心输入选项，精简版和完整版都支持。

**旧版自定义合成参数**：1.1.3 及以前，偏移非 0 时 Mod 会生成标签为 `[a]` 的滤镜输出，为此写的自定义合成参数要用 `-map "[a]"`。现在没有 `[a]` 了，`FfmpegEncoder.MigrateLegacyMuxArgs` 会把 `-map "[a]"` / `-map [a]` / `-map '[a]'` 改成 `-map 1:a:0`，并在游戏日志里记一行。参数里自己带 `-filter_complex` 或 `-lavfi` 的（可能自己定义了 `[a]`）原样保留，不改写。回归检查：`scripts/Test-LegacyMuxArgs.ps1`（调用构建出的 DLL，可选用完整版和精简版 FFmpeg 实际合成）。

这个设置是给固定偏移环境兜底的，不参与游戏时间轴，也不会影响球、滤镜或自动打击。

之前 FFmpeg mux exit code `-22` 的常见原因是输出文件名带非法字符或路径异常。`ChartRenderPaths.MakeSafeFileName()` 会：

- 去掉富文本 tag。
- 替换 Windows 非法文件名字符。
- 合并空白和下划线。
- trim 空格、点、下划线。
- 限制基础文件名长度。

## 临时文件和工作区

每次渲染在 `Workspace\CurrentRender_<时间>_<id>\` 写原始视频和音频，和成片差不多大。

- 渲染成功、取消、失败（包括合成失败）后都会删除；只有诊断模式会保留。1.1.1 及以前成功渲染后不删，只在下一次渲染时删除一小时以前的，工作区会堆积好几 GB。
- 渲染开始或 Mod 加载时，只自动清理带归属标记的普通渲染残留。诊断模式保留的目录和没有标记的旧目录会跳过。
- 工具页显示带归属标记的目录占用，确认后可以手动清理，包括保留的诊断文件（`POST /api/workspace/clean`）。

## 诊断

- 渲染日志开头记录 `Player.log offset at render start`，导出诊断包时据此只截取相关的游戏日志。
- 诊断模式（`ChartRenderDiagnosticMode`）：每 600 帧记一行 `SAMPLE` 状态、每 3000 帧记一次内存，并保留临时文件。
- 诊断包（`ChartRenderDiagnosticsExport`）：最近 3 份渲染日志、截取后的 Player.log、Player-prev.log（崩溃时用）、系统和 Mod 信息、去掉密钥的设置，以及 `Resources/LogGuide.md`。用户目录换成 `%USERPROFILE%`，令牌和密钥换成 `<hidden>`。
- `LogGuide.md` 是写给 AI 和玩家的日志分析指南。新增重要日志行时同步更新它。

## 取消和恢复

`Cancel()` 只设置 `cancelRequested = true`。主协程和后台线程会在安全点检查。

恢复状态由 `ChartRenderPlaybackController` 内部的状态快照负责：

- `RDC.auto`
- `GCS.checkpointNum`
- `Time.captureFramerate`
- `Application.targetFrameRate`
- `QualitySettings.vSyncCount`
- 编辑器选中 floor

编辑器环境还会在必要时调用 `editor.SwitchToEditMode()`。这个恢复在 `Finish()` 清掉 `IsRendering` 后还会再执行一次，避免渲染模态输入遮罩阻止切回编辑模式。

## 踩坑记录

- 不要在渲染模态窗口期间跳过 `scrController.Update`。控制器更新是画面和状态推进的一部分。
- 不要在播放 schedule 之前锚定视觉时钟，否则起点相位可能错。
- 不要把玩家输入偏移叠到渲染视觉上，渲染不是实时游玩。
- 不要用旧版 `scrConductor` 兼容分支覆盖新版逻辑。
- 不要手工拼音频，Unity `AudioRenderer` 更稳定。
- 不要自建相机链，官方 `scrCamera` 三相机链对官谱更可靠。
- 不要忽略 `render.log`。球抽搐类问题先看日志再改逻辑。
