# 《苍灵志》（Code-Lilith）｜Unity 客户端技术作品集

《苍灵志》是一款用 Unity 6 开发的 2D 动作构筑游戏。项目资料中也使用《集字书》这个名称，工程名为 Lilith。玩家把词元接到法术书上，决定一次施法怎样触发、如何飞行，以及命中后发生什么。

**我的分工**　我独立设计并实现了界面管理、事件通信、日志与多语言等通用模块，主导法术构筑规则、工程分层和存档边界的设计，也主导了战斗卡顿的排查与改动。部分功能由编程 Agent 协作实现。协作者负责剧本与部分美术。

[战斗卡顿排查](Docs/combat-save-performance.md) · [Vocalith 源码](Assets/Scripts/Vocalith) · [法术布局实验室](Tools/SpellGraphLayoutLab/README.md)

## 游戏架构与一次施法

Bootstrap 负责启动和场景交接，Kernel 管理法术、房间、奖励与存档规则，Vocalith 提供可复用的 UI、事件和持久化服务。例如，Kernel 决定何时保存清房奖励，Vocalith 负责将数据写入文件并保留备份。下图中的六个玩法模块同属 Kernel 程序集。

![完整游戏架构总览，展示 Bootstrap、Kernel、Vocalith 的职责及依赖方向](Docs/architecture.png)

玩家在背包里接入词元时，系统先在副本上校验连接，成功后才替换当前构筑。施法时，编译后的程序把攻击交给对应的执行器；一次施法派生的攻击共享预算，约束嵌套触发的深度和数量。

![一次普通施法，从背包编辑、候选图校验和编译，到战斗执行与派生预算](Docs/spell-pipeline.png)

## 从哪里读起

| 想了解的问题 | 案例与代码 |
| --- | --- |
| 同一本法术书，怎样在拖入新词元前就为它留出位置？ | [布局算法](Tools/SpellGraphLayoutLab/spell_graph_layout.py) · [示例输入](Tools/SpellGraphLayoutLab/fixtures/single_root_core.json) |
| 为什么击杀敌人会卡半秒？怎样从命中、掉落一路定位到同步保存？ | [性能排查案例与三组实测数据](Docs/combat-save-performance.md) |
| 存档写到一半或主文件损坏时，怎样保住上一次进度？ | [JSON 文件存储](Assets/Scripts/Vocalith/Persistence/PersistentJsonFileStore.cs) · [五个恢复与写入用例](Assets/Editor/Test/PersistentJsonFileStoreTests.cs) |
| 两个界面同时请求打开同一页面时，谁决定复用、排队或拒绝？ | [导航状态与结果](Assets/Scripts/Vocalith/UI/UINavigationContracts.cs) · [UIManager](Assets/Scripts/Vocalith/UI/UIManager.cs) |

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

## 在 Unity 中查看 Vocalith 和运行存档测试

用 Unity Hub 将**仓库根目录**添加为项目，以 **Unity 6000.3.9f1** 打开。首次导入由 Package Manager 解析依赖，包括 Addressables、Input System、Localization、uGUI 和 Newtonsoft Json。[依赖清单](Packages/manifest.json)

1. 打开 **Window → General → Test Runner**，选择 **EditMode**。
2. 搜索并选中 `PersistentJsonFileStoreTests`，点击 **Run Selected**。五个用例分别验证首次写入、再次写入后保留旧版本、有备份时恢复损坏主文件、无备份时隔离损坏文件，以及删除主文件时保留诊断文件。
3. 从“有备份时恢复”用例开始读：它先写入两个版本，主动损坏主文件，再检查读取值、隔离文件和修复后的主文件。每个用例使用临时缓存目录下独立创建的子目录，结束后清理。

Vocalith 的其余源码保留了游戏使用的目录与程序集边界。音频模块负责音源池和声音资源的加载与释放，UI 模块管理页面栈、弹窗和页面切换，事件、日志、本地化与确定性随机数为各模块提供公共服务。实际游戏页面、音频和翻译表由使用这些服务的项目提供。[完整源码](Assets/Scripts/Vocalith) · [程序集引用](Assets/Scripts/Vocalith/Lilith.Vocalith.asmdef)
