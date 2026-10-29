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
- **pi-lens 的 C# 扫描器读的是 Unity 生成的 `*.csproj`，不是 glob：** 那批工程文件由 Unity 生成、**用显式
  文件列表**（`src/NextTask/NextTask.Runtime.csproj` 里逐个 `Compile Include`），并且被 `.gitignore` 忽略。
  新建的 `.cs` 在 Unity 重新生成工程文件之前**不在任何工程的编译集合里**，于是该文件引用的每个兄弟类型都
  报 CS0246/CS0103——不是扫描器“看不到”，是它读的工程确实没有这个文件。判定信号：同目录里既有文件引用
  同一批符号却 clean，只有本会话新建的那个红。 -> 跑一次 Unity（`-batchmode -quit -projectPath
  src/NextTask`）重新生成 `*.csproj`；`grep -c "<新文件名>" src/NextTask/NextTask.Runtime.csproj` 应为 1。
  **权威判定仍是 `./scripts/authority.sh` + Unity 编译日志**（`error CS` 计数为 0），不要在报告里把它写成
  “未修复的 43 个错误”。 ｜ 执行者: check
