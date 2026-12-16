import 'dart:convert';
import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:path/path.dart' as p;
import 'package:starry/core/graph/user_graph_store.dart';
import 'package:starry/core/model/note.dart';
import 'package:starry/core/vault/note_vault.dart';
import 'package:starry_domain/starry_domain.dart';

void main() {
  test(
    'NoteVault reads SGline open notes and writes concept links without dropping pages or ink paths',
    () async {
      final dir = await Directory.systemTemp.createTemp('starry_vault_');
      addTearDown(() => dir.delete(recursive: true));

      final noteDir = Directory(p.join(dir.path, 'Algebra', 'Groups'));
      await noteDir.create(recursive: true);
      final noteFile = File(p.join(noteDir.path, 'note.md'));
      await noteFile.writeAsString('''---
sgline_note: 1
id: n1
title: Group Axioms
created: 2026-10-22T09:00:00Z
updated: 2026-10-22T09:05:00Z
tags:
  - algebra
pages:
  -
    id: p1
    paper: dot
    w: 595.0
    h: 842.0
    ink: ink/page-001.ink.json
customMeta: keep-me
---

<!-- wt:b1 text {"page":1,"rect":[48,48,499,80]} -->
A group has an identity element.
''');

      final vault = NoteVault(dir);
      final folders = await vault.listNoteFolders();
      expect(folders, ['Algebra/Groups']);

      final doc = await vault.read('Algebra/Groups');
      expect(doc.title, 'Group Axioms');
      expect(doc.pages.single.inkPath, 'ink/page-001.ink.json');

      await vault.writeNoteMetadata(
        doc.copyWith(sgline: const SglineRef(concepts: ['gd06', 'gd08'])),
      );

      final reloaded = await vault.read('Algebra/Groups');
      expect(reloaded.sgline?.concepts, ['gd06', 'gd08']);
      expect(reloaded.pages.single.inkPath, 'ink/page-001.ink.json');
      expect(reloaded.extra['customMeta'], 'keep-me');
      expect(reloaded.blocks.single.id, 'b1');
    },
  );

  test(
    'UserGraphStore reads legacy .sgline/graph.json when .starry/graph.json is absent',
    () async {
      final dir = await Directory.systemTemp.createTemp('starry_legacy_graph_');
      addTearDown(() => dir.delete(recursive: true));

      final now = DateTime.utc(2026);
      final legacyGraph = KnowledgeGraph()
        ..upsertNode(
          GraphNode(
            id: 'gd06',
            type: NodeType.definition,
            canonicalName: '群',
            createdAt: now,
            updatedAt: now,
          ),
        );
      final legacyFile = File(p.join(dir.path, '.sgline', 'graph.json'));
      await legacyFile.parent.create(recursive: true);
      await legacyFile.writeAsString(
        jsonEncode(
          GraphSnapshot(
            schemaVersion: GraphSnapshot.currentSchemaVersion,
            graph: legacyGraph,
            state: const AppStateSnapshot(focusedNodeId: 'gd06'),
          ).toJson(),
        ),
      );

      final store = await UserGraphStore.load(
        dir.path,
        loadSeed: () async => fail('must not load seed when legacy graph exists'),
      );
      expect(store.fromSeed, isFalse);
      expect(store.graph.resolve('群')?.id, 'gd06');
      expect(store.focusedNodeId, 'gd06');
    },
  );
}
