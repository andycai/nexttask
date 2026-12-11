# 发布流程

一次发布 = 一个版本号 + 一段 CHANGELOG + 一个 tag。`scripts/release-check.sh` 会检查它们彼此一致。

## 版本号

唯一来源是 `src/NextTask/Assets/Plugins/NextTask/package.json` 的 `version`（UPM 只认这个）。
`CHANGELOG.md`、git tag、发布说明都跟着它走，不另设版本文件。

语义化版本：破坏性变更升 major，新 API 升 minor，修复升 patch。0.x 期间按"新 API 也升 minor，
破坏性变更升 minor 并在 CHANGELOG 标注"处理。

## 发布步骤

```bash
# 1. 把 CHANGELOG 的 "## Unreleased" 改成 "## 0.2.0 — 2026-01-01"
#    内容按 Added / Changed / Fixed / Removed 归类

# 2. 改 package.json 的 version 为新版本

# 3. 自检：版本与 CHANGELOG 必须互相印证
#    打 tag 后：CHANGELOG 里必须有 "## <版本号>"
#    打 tag 前：上面第 1 步做完（有该版本号小节）即可；只有版本号等于最近的已发布 tag 时，
#    才允许停在 "## Unreleased"（表示还在攒下一个版本）
./scripts/release-check.sh

# 4. 全量验证（宿主 + IL2CPP 条件编译 + 基准自检 + 发布自检）
./scripts/ci.sh

# 5. Unity 侧验证（需编辑器与 license，CI 跑不了）
./scripts/unity-tests.sh
./scripts/il2cpp-smoke.sh     # 构建并实跑 macOS IL2CPP Player（约 10 分钟；AOT/GC/延迟归还分支）

# 6. 提交并打 tag（先 git status 确认 ProjectSettings/ 干净——smoke 会临时改写它再还原）
git status --short           # 应只剩你打算提交的文件
git add -A -- ':!src/NextTask/ProjectSettings'
git commit -m "release: v0.2.0"
git tag -a v0.2.0 -m "v0.2.0"
git push --follow-tags
```

第 3 步的顺序是刻意的：**先确认版本一致，再打 tag**。反过来做（先 tag 后改 CHANGELOG）会让
`release-check.sh` 在你已经推送 tag 之后才报错。

第 5 步不可省略。`docs/COMPATIBILITY.md` 的平台矩阵里，"已实测"的每一行都需要当次运行过；
没跑的平台保持"待验证"，不要因为发版就顺手改成支持。

## 安装方式

包根是 `src/NextTask/Assets/Plugins/NextTask/`（`package.json` 就在这一层）。

**本地路径**（开发时用，改完立即生效）：

```text
Window > Package Manager > + > Add package from disk...
选中 src/NextTask/Assets/Plugins/NextTask/package.json
```

或在 `Packages/manifest.json` 里：

```json
"com.andycai.nexttask": "file:../../path/to/nexttask/src/NextTask/Assets/Plugins/NextTask"
```

**Git URL**（分发时用）：

```json
"com.andycai.nexttask": "https://github.com/andycai/nexttask.git?path=src/NextTask/Assets/Plugins/NextTask"
```

要锁版本就加 `#v0.2.0`。**只用 tag，不要用分支名**——分支会移动，tag 不会。

`实测`：干净 `git clone` 后该路径下确有 `package.json`，`./scripts/ci.sh` 通过。
`待验证`：Unity Package Manager 实际解析 Git URL 的完整流程（需要 Unity 编辑器联网拉取）——
本仓库的自动化环境没有覆盖这一步，不在文档里声明"已支持 Git URL 安装"。

## 样例

样例在 `Samples~/BasicUsage/`，通过 `package.json` 的 `samples` 字段暴露，
在 Package Manager 的包详情页里点 Import 即可。`Samples~` 目录不会被 Unity 导入，
所以它由宿主编译（`src/NextTask.NetCoreTests/NextTask.NetCoreTests.csproj`）——
样例与 API 不一致会让构建失败，而不是烂在仓库里。

## 回滚

发布有问题时**不要**改写已推送的 tag：`git tag -d v0.2.0 && git push --delete origin v0.2.0` 会静默
打断已经锁了该 tag 的下游工程。正确做法是发一个修复版本（`0.2.1`），并在 CHANGELOG 里说明
`0.2.0` 的问题。
