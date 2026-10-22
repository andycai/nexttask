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
