# Agent Note: 在 macOS IL2CPP Player 里实跑 smoke

Status: implemented

## 问题

交付前的所有门都是 Mono：宿主测试走 stub UnityEngine，Unity 的 EditMode/PlayMode 也跑在编辑器
Mono 上。`ENABLE_IL2CPP` 的延迟归还分支只被「条件编译 + 宿主运行时」覆盖，而 AOT 泛型实例化、
Boehm GC 与真正的 IL2CPP PlayerLoop 从未执行过。`docs/COMPATIBILITY.md` 因此把 IL2CPP 一栏留成
「仅条件编译」，这是当时最大的未验证缺口。

## 决策

1. **用 `extraScriptingDefines`，不加快照 define。** `BuildPlayerOptions.extraScriptingDefines =
   { "NEXTTASK_PLAYER_SMOKE" }` 只作用于这一次构建；`PlayerSmoke.cs` 整文件包在该宏里，靠
   `[RuntimeInitializeOnLoadMethod(AfterSceneLoad)]` 自启动。`PlayerBuildGate` 因此不需要在编译期
   引用 smoke 类型，`ProjectSettings.asset` 也不会被永久污染（脚本额外快照/还原 `ProjectSettings/`，
   因为切目标与后端本身会改写它）。
2. **smoke 放 Runtime，不放测试程序集。** `NextTask.Tests.asmdef` 有 `defineConstraints =
   ["UNITY_INCLUDE_TESTS"]`，Player 构建不会编入；把 12 项检查放进 `Runtime/Internal/PlayerSmoke.cs`
   才能进包，代价是它们与发布程序集同处一棵目录树，靠宏隔离。
3. **先做 macOS，不先做 WebGL。** 本机 `PlaybackEngines` 只有 MacStandaloneSupport 的 il2cpp 变体；
   WebGL 缺模块。macOS IL2CPP 已经覆盖 AOT 与真实 PlayerLoop 主线（GC/延迟归还只有间接证据），WebGL 的增量价值是 High stripping
   与浏览器运行时，留给 `unity-build.sh WebGL` 那道单独的门。
4. **裁剪保持 Low。** 这道门问的是「AOT 后端行为对不对」，不是「裁剪后还在不在」；把 stripping 抬到
   High 会让一个链接失败看起来像运行时缺陷，WebGL 门才是裁剪的归属处。
5. **等待按真实时钟。** headless Player 帧率远高于 60 fps，`DelayFrame(60)` 可能早于 0.05s 的真实期限
   跑完。凡是等真实期限的检查按 `Time.realtimeSinceStartupAsDouble` 轮询，帧数只用于帧序断言。

## 曾考虑的替代方案

- **常驻 smoke define + 专用场景**：需要在 `ProjectSettings` 里长期维护一个开关和一份场景资产，
  而 `extraScriptingDefines` 每次构建自带，零残留。
- **只构建不运行**（沿用 `PlayerBuildGate` 的原形态）：构建成功不能证明启动后真实 PlayerLoop 里的
  池化归还与 200 次 await 真的跑通——这些断言只在运行时才成立。
- **EDITOR 侧调用 smoke 类型**：会让 smoke 代码进入编辑器编译，`#if` 隔离就失效了；改为 Player 内的
  自启动。

## 取证

`./scripts/il2cpp-smoke.sh`（实测，2026-12-11）：构建 `Builds/macOS/NextTask.app`（IL2CPP，Low
stripping），`-batchmode -nographics` 启动，12/12 PASS，日志含 `PLAYER SMOKE INFO backend IL2CPP`
（由 `#if ENABLE_IL2CPP` 输出）、`PLAYER SMOKE OK (12 checks)` 与
`PLAYER SMOKE PASS Yield(FixedUpdate) resumes inside the fixed timestep`，脚本 exit=0。产物是
Mach-O universal（`file` 显示 x86_64 + arm64），本机 `uname -m` 为 arm64，脚本现在会用 `file`
断言 arm64 切片存在，因此实跑的是 **arm64 IL2CPP Player**。

两轮复审（独立执行者）之后：`0d14339` 上由独立角色复跑，exit=0、12/12、运行前后 `git status` 干净、
`ProjectSettings/` 还原后与 HEAD 字节一致；用修复前的 11 PASS + 1 FAIL 日志（`/tmp/sp2.log`）复算，
现行判定会在 backend 标记处 exit 1——证明判定会红。第二轮复审剩下的问题由 `5bd3387` 处理：
`fail_count` 只数单项失败、主机 arm64 时断言二进制有 arm64 切片、`find -print -quit`（pipefail 下不再
SIGPIPE）、快照改用 `.complete` 哨兵、删掉死变量 `resumed`。

第三轮独立复审（`0d14339` + `5bd3387` + `30bda93`）在 `30bda93` 上再跑一遍：exit=0、12/12、
`verify.sh full` 5× `ALL TESTS PASSED`，运行前后 `git status` 干净（`实测`）。

注意断言边界：GC 与延迟归还没有独立断言（`TaskTracker` 的断言在 Player 构建里被编掉），
「它们真的执行了」只有「12/12 + 200 次池化 await 通过」的间接证据，`docs/COMPATIBILITY.md` 按此措辞。

## 后果

- 改了 runtime 行为后，除 `verify.sh` / `unity-tests.sh` 外应补跑 `il2cpp-smoke.sh`；一次约 10 分钟
  （IL2CPP 缓存命中时更短），所以不进默认 verify 序列，靠复审与发布前检查触发。
- 已验证的是 **macOS arm64 IL2CPP Player**（universal 产物，本机 arm64 切片）。iOS/Android/WebGL Player、ARM64 真机、HybridCLR 仍未验证，
  `docs/COMPATIBILITY.md` 的平台矩阵按此分栏，不得把「macOS Player 通过」写成「IL2CPP 已验证」。
- `ToCoroutine` 的停止/故障竞争另有确定性接缝 `NextTaskCoroutineSeam`（只在 `NEXTTASK_TESTING` 下编译，
  `Tests.CoroutineRace.cs` 四个窗口逐个走到，其中一个靠 `InStopBeforeExchange` + 辅助线程进到跨线程取回
  分支）；它不进 Player 构建，所以与 smoke 是两条证据，只覆盖 CoreCLR 宿主。接缝有两条门：`verify.sh`
  在 `NEXTTASK_TESTING` pass 上要求 race 用例的标记行出现，并在普通构建的 dll 上 `strings` 断言类型不存在。
- 12 项检查是 smoke 不是穷举：它钉住的是「启动、帧/时间等待、超时两分支、协程桥、取消、池化复用、
  `AsTask` 映射」这条主路径在新后端上仍然成立。
