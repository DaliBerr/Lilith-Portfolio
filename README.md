# 《苍灵志》（Code-Lilith）｜Unity 客户端技术作品集

**[下载 Windows 试玩版](https://github.com/DaliBerr/Lilith-Portfolio/releases/latest/download/Lilith-Windows.zip)　·　[实机短片 MP4](https://github.com/DaliBerr/Lilith-Portfolio/releases/latest/download/Lilith-Quick-Play.mp4)　·　[图文指南](Docs/QuickPlay/README.md)**

把「追」装到「箭」上，原本直飞的箭就会拐弯追敌。再把「触」接到元素法术上，第一发命中时，下一发就会飞出去。

[![苍灵志实机画面，三种元素从同一本法术书中释放](Docs/QuickPlay/preview.gif)](https://github.com/DaliBerr/Lilith-Portfolio/releases/latest)

**第一次玩**　完整解压后运行 `Lilith.exe`，选择「快速体验」。用 WASD 移动，鼠标瞄准，按住左键施法。背包自动打开后，把「追」拖到「箭」旁的亮格。再试着瞄偏一点，观察弹道的变化。

快速体验只在作品集版开放，不占用存档位。想从头体验故事，选择「新的开始」并开启引导。[版本说明](https://github.com/DaliBerr/Lilith-Portfolio/releases/latest) · [玩法与开发工具演示（1 分 34 秒）](https://github.com/DaliBerr/Lilith-Portfolio/releases/tag/demo-video)

## 项目与个人分工

《苍灵志》是一款用 Unity 6 开发的 2D 肉鸽构筑游戏。项目资料中也使用《集字书》这个名称，工程名为 Lilith。玩家把词元接到法术书上，决定一次施法怎样触发、如何飞行，以及命中后发生什么。游戏包含两章流程、13 个战斗房（其中 3 场精英战）、2 个 Boss 和 46 种可获取的法术组件；游戏工程维护近 2,000 个 EditMode 测试和 78 项编辑器菜单工具，这个仓库收录其中可以单独阅读的部分。

**我的分工**　我独立设计并实现了界面导航、事件通信、日志以及基于 Unity Localization 的多语言接入等通用模块，主导法术构筑规则、工程分层和存档边界的设计，也主导了战斗卡顿的排查与优化。协作者负责剧本与部分美术。

[UI 导航示例](#ui-导航示例) · [战斗卡顿排查](Docs/combat-save-performance.md) · [法术图校验](Assets/Scripts/SpellGraph) · [Vocalith 源码](Assets/Scripts/Vocalith) · [法术布局实验室](Tools/SpellGraphLayoutLab/README.md)

## 游戏架构与一次施法

Bootstrap 负责启动和场景交接，Kernel 管理法术、房间、奖励与存档规则，Vocalith 提供可复用的 UI、事件和持久化服务。例如，Kernel 决定何时保存清房奖励，Vocalith 负责将数据写入文件并保留备份。下图中的六个玩法模块同属 Kernel 程序集。

![完整游戏架构总览，展示 Bootstrap、Kernel、Vocalith 的职责及依赖方向](Docs/architecture.png)

玩家在背包里接入词元时，系统先在副本上校验连接，成功后才替换当前构筑。施法时，编译后的程序把攻击交给对应的执行器；一次施法派生的攻击共享预算，约束嵌套触发的深度和数量。

![一次普通施法，从背包编辑、候选图校验和编译，到战斗执行与派生预算](Docs/spell-pipeline.png)

图中“候选图校验”和“派生预算”两段收录在 [SpellGraph](Assets/Scripts/SpellGraph)，是一个不引用 UnityEngine 的纯 C# 程序集。构筑是挂在法术书四个根槽上的词元森林：用入度计数保证每个词元只有一个父节点，用父子类型表约束多重施法、核心、行为、结果与触发器之间的连接，再用三色 DFS 区分“成环”和“只是没接上”。所有编辑先在副本上完成并整体校验，通过后才替换原图；读档数据走同一套校验。作品集版本从游戏的 Kernel 中抽出，去掉了词元资产、背包所有权和旧存档兼容；另外对根不可达的节点补做了一遍 DFS，使“把核心拖到自己子孙下面”报告为成环，而不只是不可达。

## 从哪里读起

| 想了解的问题 | 案例与代码 |
| --- | --- |
| 玩家怎样把火球接成「命中后放出追踪冰弹」？编辑时如何拒绝非法连接，施法时如何限制连续触发？ | [图校验](Assets/Scripts/SpellGraph/SpellGraph.cs) · [副本编辑](Assets/Scripts/SpellGraph/SpellGraphEditor.cs) · [派生预算](Assets/Scripts/SpellGraph/SpellExecutionBudget.cs) · [图编辑与派生预算测试](Assets/Editor/Test/SpellGraph) |
| 同一本法术书，怎样在拖入新词元前就为它留出位置？ | [布局算法](Tools/SpellGraphLayoutLab/spell_graph_layout.py) · [示例输入](Tools/SpellGraphLayoutLab/fixtures/single_root_core.json) |
| 为什么击杀敌人会卡半秒？怎样从命中、掉落一路定位到同步保存？ | [性能排查案例与三组实测数据](Docs/combat-save-performance.md) |
| 存档写到一半或主文件损坏时，怎样保住上一次进度？ | [JSON 文件存储](Assets/Scripts/Vocalith/Persistence/PersistentJsonFileStore.cs) · [五个恢复与写入用例](Assets/Editor/Test/PersistentJsonFileStoreTests.cs) |
| 两个界面同时请求打开同一页面时，谁决定复用、排队或拒绝？ | [背包与道具详情示例](#ui-导航示例) · [导航状态与结果](Assets/Scripts/Vocalith/UI/UINavigationContracts.cs) |

## UI 导航示例

玩家在背包里双击同一道具，应当只看到一个详情弹窗。关闭详情后回到原背包。如果详情缺少数据，玩家仍能操作背包并重新选择道具。

[背包与详情的两个路由](Assets/Examples/Navigation/InventoryNavigationExample.cs) 都调用 `UIManager.Open`。背包使用 `PushScreen` 和 `ReuseExisting`，再次打开栈顶背包会取得同一实例。详情使用 `Modal` 和 `Reject`，同类型弹窗正在排队或已经打开时，重复请求会收到 `RejectedDuplicate`。

```csharp
var inventory = InventoryNavigationExample.OpenInventory(ui);
yield return inventory;
var details = InventoryNavigationExample.OpenItemDetails(ui, "火球词元");
yield return details;
if (details.Succeeded)
    yield return ui.Close(details.Screen);
```

[三个 EditMode 测试](Assets/Editor/Test/Navigation/InventoryNavigationTests.cs) 分别检查重复打开背包、双击并关闭详情、准备失败后重试。第三个测试先打开背包，再提交缺少道具名的详情请求。它检查返回值 `PrepareFailed`、导航栈版本、背包的可交互状态，以及临时详情页是否被释放，最后用有效数据重试。测试使用游戏的 [UIManager](Assets/Scripts/Vocalith/UI/UIManager.cs)，在内存里创建示例页面，不需要游戏场景或 Addressables 资源。可在 Test Runner 的 **EditMode** 中搜索 `InventoryNavigationTests` 运行。

## 运行法术书布局实验室

布局从中心向四个方向展开。真实词元和预留空槽占据方格，连接线沿格间的窄通道行走。同一分支可以共用一段干线，不同网络之间要避开交叉。默认格宽与通道宽之比为 4∶1，输入上限为 64 个真实词元。

![示例输出，中心法术书向北接出两个真实词元，其余位置保留空槽](Docs/spell-layout.png)

*图由下方命令生成。改动示例里的连接槽位，可以观察整条分支如何随方向旋转。*

从仓库根目录执行以下命令。示例使用 Python 3.14 和 Windows PowerShell。

```powershell
py -3.14 -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r Tools/SpellGraphLayoutLab/requirements.txt
.\.venv\Scripts\python.exe Tools/SpellGraphLayoutLab/spell_graph_layout.py --input Tools/SpellGraphLayoutLab/fixtures/single_root_core.json --output-dir Temp/SpellGraphLayoutLab
.\.venv\Scripts\python.exe -m pytest Tools/SpellGraphLayoutLab/tests -q
```

在 macOS 或 Linux 上，用 `python3.14 -m venv .venv` 创建环境，后续命令使用 `.venv/bin/python`。打开 `Temp/SpellGraphLayoutLab/single_root_core.png` 即可看到上图；同目录的 SVG 适合放大查看，布局 JSON 记录每个节点、走线和包围盒。24 项测试包括输入乱序后的布局一致性、256 个固定种子的随机图、64 词元边界和非法拓扑。[实验室说明](Tools/SpellGraphLayoutLab/README.md)

## 在 Unity 中查看源码和运行测试

用 Unity Hub 将**仓库根目录**添加为项目，以 **Unity 6000.3.9f1** 打开。首次导入由 Package Manager 解析依赖，包括 Addressables、Input System、Localization、uGUI 和 Newtonsoft Json。[依赖清单](Packages/manifest.json)

1. 打开 **Window → General → Test Runner**，选择 **EditMode**。
2. 搜索并选中 `PersistentJsonFileStoreTests`，点击 **Run Selected**。五个用例分别验证首次写入、再次写入后保留旧版本、有备份时恢复损坏主文件、无备份时隔离损坏文件，以及删除主文件时保留诊断文件。
3. 从“有备份时恢复”用例开始读：它先写入两个版本，主动损坏主文件，再检查读取值、隔离文件和修复后的主文件。每个用例使用临时缓存目录下独立创建的子目录，结束后清理。
4. 再选中 `SpellGraphTests` 和 `SpellExecutionBudgetTests`。前者覆盖合法嵌套构筑、拖到自己子孙下面被判为成环且原图不变、读档出现双父节点、离线环与孤立分支的区分、端口与容量限制、拖拽预览不提交、负数槽位被拒绝后保留原图，以及按槽位顺序取下整棵子树；后者的 4 个用例验证嵌套深度、执行次数、攻击实例上限和整批预检。推荐从 `MoveCoreUnderItsOwnDescendant_IsRejectedAsCycle_AndGraphIsUnchanged` 读起。

Vocalith 的其余源码保留了游戏使用的目录与程序集边界。音频模块负责音源池和声音资源的加载与释放，UI 模块管理页面栈、弹窗和页面切换，事件、日志、本地化与确定性随机数为各模块提供公共服务。实际游戏页面、音频和翻译表由使用这些服务的项目提供。[完整源码](Assets/Scripts/Vocalith) · [程序集引用](Assets/Scripts/Vocalith/Lilith.Vocalith.asmdef)

**关于编程 Agent**　开发中使用 Claude Code、Codex 协作。架构设计、任务拆解、代码评审与验收由我负责，部分功能代码由 Agent 实现。

另一个作品：[Colo-3D 源码节选](https://github.com/DaliBerr/Colo-Portfolio)，Unity 3D 工厂建造原型中的存档框架、区块地形无缝法线和网格绘制。
