# Spell Graph Layout Lab

这是一个与 Unity 完全隔离的离线实验工具，用于验证中心法术书向四周展开的正交方格树布局。

当前默认使用 V2 `compact_channels` 模型：真实 Token 与空语义槽占据放置格，线路只走相邻放置格之间的窄通道。词元边长与通道宽度默认为 `4:1`；不同 net 禁止共线或交叉，同一 Root/Trigger net 可以共享干线。输入拓扑仍是 V1，输出报告显式记录真实节点、虚拟槽、双倍整数通道坐标和物理包围盒。

## 使用

运行单个输入：

```powershell
python Tools/SpellGraphLayoutLab/spell_graph_layout.py `
  --input Tools/SpellGraphLayoutLab/fixtures/single_root_core.json `
  --output-dir Temp/SpellGraphLayoutLab `
  --token-units 4 `
  --channel-units 1
```

运行标准案例和 256 个固定种子随机案例：

```powershell
python Tools/SpellGraphLayoutLab/spell_graph_layout.py `
  --suite `
  --output-dir Temp/SpellGraphLayoutLab
```

运行工具自身测试：

```powershell
python -m pytest Tools/SpellGraphLayoutLab/tests -q
```

输出包含 PNG、SVG、V2 布局 JSON 和套件汇总。固定套件还会验证旧 full-cell 基线与新版紧凑面积的差值。`Temp/SpellGraphLayoutLab` 仅保存本地实验结果，不接入 Unity 资产导入。

布局会自动补齐以下视图专用虚拟槽，但不会修改输入或计入 64 Token 上限：

- 四个法术书根槽。
- Root 容量内缺失的 Core 槽。
- Core 的一个 Behavior 槽和两个 Result 槽。
- Trigger 容量内缺失的 Core 槽。
