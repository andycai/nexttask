# MEMORY

> Agent 运行记忆：环境事实、工具怪癖与跨会话工作约定。本文件由目标项目拥有，`copy` 只写一次。

## 写什么

一行一条 `- **主题：** 内容`；只写源码、配置与文档里读不到的事实——必须设置的路径与版本号、环境变量名（不写值）、工具怪癖（`X 会怎样 -> 改用 Y`）、跨会话约定（这个项目里谁跑测试、提交前必须做什么）。

## 不写什么

需要事件叙事的教训（`现象 -> 正确做法`）归 [`LESSONS.md`](LESSONS.md)；方案权衡归 Agent Note；沟通人格与偏好归 [`USER.md`](USER.md)。同一个事实只落一处，冲突时以更具体的文件为准。

## 记忆

> 你自己的条目写在下面。
- **Unity 编辑器路径：** `/Applications/Unity/Unity.app/Contents/MacOS/Unity`（2022.3.60f1，Hub 手工记录的位置；`/Applications/Unity.app` 不存在）。`scripts/unity-tests.sh` 的默认值即此路径。
- **宿主测试工程：** `src/NextTask.NetCoreTests`（Unity 源码 + `Stubs.cs` 一起编译）；它不定义 `UNITY_EDITOR`，所以 `[Conditional("UNITY_EDITOR")]` 的 `TaskTracker` 调用在该工程里被编译期删除。
- **pi-lens 的 C# 扫描器对“本次会话新增的跨文件符号”会持续报 CS0103/CS0117：** 新建 `DelayType`、新增
  `PlayerLoopHelper.LoopItemFailureCount` 这类符号后，`lens_diagnostics` 会反复报“不存在”，即使
  `dotnet build` 干净通过、`./scripts/authority.sh` 三趟 `ALL TESTS PASSED`、对应测试已实际执行（能跑 =
  能编译）。判定信号：报错行号可能超出文件真实行数，或指向的新增行在同一文件里、而缺失的符号定义在**另一个**
  文件。 -> 以 `./scripts/authority.sh` 为准，在回复里写明冲突并附三条证据（干净重建 0 error / authority 全绿 /
  该路径的测试实际输出），不要反复重新探测、也不要因此改代码。 ｜ 执行者: check
