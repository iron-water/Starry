# Starry knowledge graph & open-vault architecture

Starry is a standalone knowledge-graph explorer and study-map builder that works directly over open `note.md` vault folders (such as vaults created by [SGline](https://github.com/iron-water/SGline)).

## 1. Pure-Dart domain package (`packages/starry_domain/`)

```text
packages/starry_domain/
  lib/src/graph/            GraphNode, GraphEdge, KnowledgeGraph, GraphTraversal
  lib/src/graph/normalization/  NameNormalizer, NodeDeduplicator
  lib/src/graph/validation/     GraphValidator
  lib/src/expansion/            GraphMerger (transactional candidate merge)
  lib/src/data/                 SeedParser/SeedLoader, GraphSnapshot, repository interface
  assets/seed/group_theory_v1.json
  test/                         unit tests (package:test, no Flutter dependency)
```

- Zero Flutter or platform plugin dependencies so the core engine runs under plain `dart test` as well as inside the Flutter UI.
- `KnowledgeGraph.upsertEdge` cleanly clears stale edge indexes when replacing an existing edge ID with updated endpoints.

## 2. Flutter application (`app/`)

| Layer / File | Role |
|---|---|
| `lib/core/model/` | Note, page, block, and `SglineRef` YAML frontmatter metadata |
| `lib/core/format/note_codec.dart` | Reads & writes `note.md` frontmatter and block anchors while preserving unknown YAML keys verbatim |
| `lib/core/vault/note_vault.dart` | Lists open vault notes and atomically updates `sgline.concepts` without touching `ink/*.ink.json` |
| `lib/core/graph/graph_service.dart` | Loads bundled seed once and overlays user additions from `.starry/graph.json` (with legacy `.sgline/graph.json` fallback) |
| `lib/core/study/study_graph_builder.dart` | Extracts study steps (`study: {kind, turn}` and `Topic: …`), links concepts transactionally via `GraphMerger`, and updates `.starry/study-index.json` |
| `lib/core/graph_view/graph_layout.dart` | Deterministic topological layer layout ($O(V + E + V\log V)$) with uniform spatial grid viewport culling & hit testing |
| `lib/features/knowledge/` | `GraphScreen`, `GraphMapView`, `ConceptSheet`, `ConceptAddSheet`, `knowledge_providers.dart` |
| `lib/features/notes/` | `NoteVaultSheet` and `NotePassageSheet` to browse vault notes and inspect/highlight source blocks with LaTeX rendering |

## 3. Open note frontmatter convention

Starry reads and writes `sgline.concepts` inside each `<note>/note.md` frontmatter block:

```yaml
sgline:
  concepts:
    - gd06
    - gd14
```

- Concept IDs are normalized (sorted and deduplicated) on save. Clearing all linked concepts removes the `sgline` mapping cleanly while keeping all other YAML metadata intact.
- Starry stores its derived graph and study index in `.starry/graph.json` and `.starry/study-index.json` inside the vault directory (reading legacy `.sgline/` paths if `.starry/` does not exist yet).

## 4. Incremental build & source passage linking

When the user triggers **Build knowledge graph** in Starry:

1. `StudyGraphBuilder` scans `note.md` blocks tagged with study steps (`note` / `example` / `selfTest` / `mistakeReview`) and `Topic: …` markers.
2. Concept names and aliases are matched longest-first via `NameNormalizer`, so composite terms (such as 「陪集」) do not falsely collide with substrings (such as 「集」).
3. Sequential study dependencies respect node kind invariants (proposition → definition links stay `related` rather than inverted `dependency`).
4. Merging uses `GraphMerger`, keeping repeated runs transactional and idempotent while recording teaching blocks in `StudyIndex`.
5. Tapping a source passage entry in a concept detail sheet opens `NotePassageSheet` directly onto the matching Markdown/LaTeX block in the note.
