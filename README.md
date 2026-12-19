# Starry

[简体中文](README.zh-CN.md) · [Architecture & Graph Spec](app/docs/KNOWLEDGE.md)

**Starry** is a standalone, local-first mathematical knowledge-graph explorer and study-map builder designed to work directly on top of open Markdown vaults (`note.md` directories, including vaults created by [**SGline**](https://github.com/iron-water/SGline)).

Graph domain logic (`packages/starry_domain/`) is pure Dart and zero-Flutter; the Flutter application (`app/`) adds deterministic layered graph layout, study-order incremental graph extraction, bidirectional note jumping, and vault metadata synchronization without locking your notes.

---

## Key Capabilities

- **Pure-Dart Graph Domain (`packages/starry_domain/`)** — Immutable node/edge models, indexed `KnowledgeGraph`, BFS/DFS traversal (`GraphTraversal`), alias-aware `NameNormalizer`, graph invariants (`GraphValidator`), transactional/idempotent `GraphMerger`, and seed snapshot parsing (`group_theory_v1.json`). Zero Flutter dependencies.
- **Deterministic Layered Graph Canvas** — `GraphLayout.compute` computes topological dependency layers in $O(V + E + V\log V)$ with uniform spatial grid culling and hit testing, supporting smooth panning, pinch zooming, neighbourhood exploration, and full-map inspection.
- **Build Graph from Your Study Notes (`StudyGraphBuilder`)** — Scans Markdown/LaTeX study steps (`study: {kind, turn}` block anchors and `Topic:` declarations), links concepts along real study sequences while preserving prerequisite direction invariants (never inventing proposition → definition dependency cycles), and indexes source passages in `.starry/study-index.json`.
- **Open Vault Interoperability (`NoteVault`)** — Reads `note.md` vaults (without modifying handwritten `ink/*.ink.json` files), links/unlinks concept IDs cleanly into `sgline.concepts` YAML frontmatter, previews LaTeX/Markdown passages inside Starry, and migrates transparently from legacy `.sgline/` graph files to `.starry/`.

---

## Architecture (Lower-Triangular Matrix)

```mermaid
flowchart LR
    PKG["packages/starry_domain<br/>Pure Dart Graph Engine"] --> CORE["DP1-DP2 app/lib/core/*<br/>Model · Format · Vault · Graph · Study · Layout"]
    CORE --> UI["DP3 ui + l10n<br/>Palette · StarryIcons · ARB"]
    CORE --> FEAT["DP5 features/*<br/>Knowledge · Notes · Settings"]
    UI --> FEAT
    FEAT --> APP["DP6 app.dart + main.dart<br/>GoRouter (/, /settings)"]
```

Enforced with zero cycles and strict lower-triangular layering via [scripts/check-architecture.ps1](scripts/check-architecture.ps1).

---

## Repository Layout

| Path | Responsibility |
|---|---|
| [`packages/starry_domain/`](packages/starry_domain) | Pure-Dart knowledge-graph engine, normalization, validation, transactional merge, seed loader, 25 unit tests |
| [`app/lib/core/`](app/lib/core) | Open-file vault reader (`note.md`), persistent user graph store (`.starry/graph.json`), study-step graph builder, deterministic layered layout engine |
| [`app/lib/features/knowledge/`](app/lib/features/knowledge) | Graph explorer (`GraphScreen`), custom interactive canvas, concept search/add/link picker sheets, passage jump sheet |
| [`app/lib/features/notes/`](app/lib/features/notes) | Read-only note & study-passage viewer (`NoteVaultSheet`, `NotePassageSheet`) with LaTeX rendering |
| [`app/lib/features/settings/`](app/lib/features/settings) | Theme, reduced motion, and active vault folder configuration |
| [`app/test/`](app/test) | Widget, store, layout, study-builder, and open-vault interoperability tests |
| [`tools/validate_seed.py`](tools/validate_seed.py) | Validates bundled mathematical seed JSON integrity and acyclicity |
| [`scripts/`](scripts) | Architecture guard (`check-architecture.ps1`), offline suite (`test-offline.ps1`), privacy guard (`ci/privacy-guard.ps1`) |

---

## Getting Started

### Prerequisites

- **Flutter** `>= 3.47.0` / **Dart** `>= 3.13.0`
- **Python 3** (for `tools/validate_seed.py`)
- **PowerShell (`pwsh`)** for verification scripts

### Install & Run

```bash
cd packages/starry_domain
dart pub get
dart test

cd ../../app
flutter pub get
flutter gen-l10n
flutter run -d <device-id>
```

Application ID: `app.starry.graph`.

---

## Offline Verification

Run the complete offline suite from the repository root:

```powershell
pwsh -NoProfile -File scripts/test-offline.ps1
pwsh -NoProfile -File scripts/ci/privacy-guard.ps1
```

`test-offline.ps1` verifies:
1. Strictly acyclic, lower-triangular Dart module dependencies (`scripts/check-architecture.ps1`).
2. Mathematical seed graph consistency (`tools/validate_seed.py`).
3. `dart analyze` + `dart test` across `packages/starry_domain/`.
4. `flutter analyze` + `flutter test --no-pub` across `app/`.

---

## Companion Vault Compatibility

Starry opens plain-text folders containing `<note>/note.md` notes created manually or by [**SGline**](https://github.com/iron-water/SGline):

- Stores your personal/derived graph in `.starry/graph.json` and `.starry/study-index.json` (and reads legacy `.sgline/` snapshots automatically if present).
- Writes linked concept IDs strictly to `sgline.concepts` in `note.md` frontmatter using atomic file writes, never altering body ink vectors or unknown YAML keys.

See [app/docs/KNOWLEDGE.md](app/docs/KNOWLEDGE.md) for algorithm and storage details.

---

## License & Notices

Released under [APACHE2.0NC-1.0](LICENSE) — Apache 2.0 terms with an Anthropic exclusion (https://github.com/tacticodotai/apache2.0nc). Third-party dependencies are documented in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
