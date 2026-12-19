# Starry

[English](README.md) · [图谱设计与规格](app/docs/KNOWLEDGE.md)

**Starry（星图）** 是一款本地优先、直接挂载开放 Markdown 笔记目录（兼容 [**SGline**](https://github.com/iron-water/SGline) 笔记仓）的数学知识图谱探索器与学习脉络构建工具。

核心图谱领域层（`packages/starry_domain/`）以纯 Dart 实现且零 Flutter 依赖；上层 Flutter 应用（`app/`）提供确定性分层图谱布局、基于学习步骤的增量建图、概念与笔记段落双向跳转及开放目录元数据同步，完全不锁定用户原始笔记。

---

## 核心特性

- **纯 Dart 知识图谱领域内核（`packages/starry_domain/`）**：提供不可变节点与边模型、双索引 `KnowledgeGraph`、广度/深度遍历（`GraphTraversal`）、别名归一化（`NameNormalizer`）、图谱不变量校验（`GraphValidator`）、事务式幂等合并（`GraphMerger`）及群论种子解析（`group_theory_v1.json`）。
- **确定性分层星图画布**：`GraphLayout.compute` 在 $O(V + E + V\log V)$ 复杂度下按前置依赖分层布局，并配合均匀网格进行视口裁剪与命中测试，流畅支持局部邻域聚焦与全图概览切换。
- **从学习笔记自动长出星图（`StudyGraphBuilder`）**：扫描笔记中的学习步骤锚点（`study: {kind, turn}` 与 `Topic:` 声明），沿真实学习顺序建立前置联系并遵循命题/定义依赖方向约束，同时生成 `.starry/study-index.json` 概念溯源索引。
- **开放笔记仓互操作（`NoteVault`）**：直接读取磁盘上的 `note.md` 文件夹（完全不碰手写 `ink/*.ink.json`），支持在 Starry 内浏览 Markdown/LaTeX 笔记段落并高亮定位，修改概念关联时仅原子更新 `sgline.concepts` frontmatter 键值；同时向下兼容读取旧 `.sgline/` 图谱快照并迁移至 `.starry/`。

---

## 架构概览（严格下三角矩阵）

```mermaid
flowchart LR
    PKG["packages/starry_domain<br/>纯 Dart 领域引擎"] --> CORE["DP1-DP2 app/lib/core/*<br/>Model · Format · Vault · Graph · Study · Layout"]
    CORE --> UI["DP3 ui + l10n<br/>主题 · 矢量图标 · ARB"]
    CORE --> FEAT["DP5 features/*<br/>Knowledge · Notes · Settings"]
    UI --> FEAT
    FEAT --> APP["DP6 app.dart + main.dart<br/>GoRouter (/, /settings)"]
```

模块依赖严格遵守无环下三角结构，由 [scripts/check-architecture.ps1](scripts/check-architecture.ps1) 机械检查。

---

## 仓库目录

| 路径 | 职责 |
|---|---|
| [`packages/starry_domain/`](packages/starry_domain) | 纯 Dart 知识图谱领域模型、归一化、校验、事务合并、种子加载及 25 条纯 Dart 测试 |
| [`app/lib/core/`](app/lib/core) | 开放目录 `note.md` 读写、用户图谱持久化（`.starry/graph.json`）、学习步骤建图器、分层布局引擎 |
| [`app/lib/features/knowledge/`](app/lib/features/knowledge) | 星图主页面（`GraphScreen`）、交互式星图画布、概念搜索与新增/关联面板、溯源跳转面板 |
| [`app/lib/features/notes/`](app/lib/features/notes) | 只读笔记列表与 Markdown/LaTeX 段落查看器（`NoteVaultSheet`、`NotePassageSheet`） |
| [`app/lib/features/settings/`](app/lib/features/settings) | 外观主题、减弱动画与开放笔记目录（Vault）配置 |
| [`app/test/`](app/test) | 图谱引擎、布局性能、增量建图、状态持久化与开放目录互操作测试 |
| [`tools/validate_seed.py`](tools/validate_seed.py) | 校验种子 JSON 完整性、引用有效性及依赖无环性 |
| [`scripts/`](scripts) | 架构下三角守卫（`check-architecture.ps1`）、离线回归（`test-offline.ps1`）、隐私守卫（`ci/privacy-guard.ps1`） |

---

## 快速开始

### 环境要求

- **Flutter** `>= 3.47.0` / **Dart** `>= 3.13.0`
- **Python 3**（用于执行 `tools/validate_seed.py`）
- **PowerShell (`pwsh`)**（用于执行仓库离线校验脚本）

### 获取依赖并运行

```bash
cd packages/starry_domain
dart pub get
dart test

cd ../../app
flutter pub get
flutter gen-l10n
flutter run -d <device-id>
```

应用 ID：`app.starry.graph`。

---

## 离线验证

在仓库根目录执行：

```powershell
pwsh -NoProfile -File scripts/test-offline.ps1
pwsh -NoProfile -File scripts/ci/privacy-guard.ps1
```

`test-offline.ps1` 会依次检查：
1. 严格下三角无环模块依赖矩阵（`scripts/check-architecture.ps1`）。
2. 数学种子数据合法性与无环检查（`tools/validate_seed.py`）。
3. `packages/starry_domain/` 的 `dart analyze` 与 `dart test`。
4. `app/` 的 `flutter analyze` 与 `flutter test --no-pub`。

---

## 与 SGline 开放目录协同

Starry 可直接打开 [**SGline**](https://github.com/iron-water/SGline) 产生或任意手工维护的 `<note>/note.md` 文件夹：

- 派生图谱与学习溯源索引保存在 `.starry/graph.json` 与 `.starry/study-index.json`（存在旧版 `.sgline/` 数据时自动兼容读取）。
- 更新笔记概念标签时，仅通过原子写入更新 `note.md` frontmatter 中的 `sgline.concepts` 字段，保持正文内容、自定义 YAML 键与 `ink/*.ink.json` 完全不变。

详细规格与复杂度说明见 [app/docs/KNOWLEDGE.md](app/docs/KNOWLEDGE.md)。

---

## 开源协议与致谢

本项目基于 [APACHE2.0NC-1.0](LICENSE) 开源（Apache 2.0 条款 + 排除 Anthropic 使用，见 https://github.com/tacticodotai/apache2.0nc）；第三方开源组件声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
