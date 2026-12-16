import 'dart:convert';
import 'dart:io';

import 'package:path/path.dart' as p;

import '../model/block.dart';
import '../model/note.dart';
import '../vault/atomic_file.dart';
import 'study_model.dart';

/// One place in the notes where a concept was studied.
class StudyRef {
  const StudyRef({
    required this.notePath,
    required this.noteTitle,
    required this.blockId,
    required this.page,
    required this.step,
    required this.excerpt,
  });

  final String notePath;
  final String noteTitle;
  final String blockId;
  final int page;
  final StudyStepKind step;
  final String excerpt;

  Map<String, Object?> toJson() => {
    'note': notePath,
    'title': noteTitle,
    'block': blockId,
    'page': page,
    'step': step.name,
    'excerpt': excerpt,
  };

  static StudyRef? fromJson(Object? json) {
    if (json is! Map) return null;
    final note = json['note'];
    final block = json['block'];
    if (note is! String || block is! String) return null;
    return StudyRef(
      notePath: note,
      noteTitle: json['title'] is String ? json['title'] as String : '',
      blockId: block,
      page: (json['page'] as num?)?.toInt() ?? 1,
      step: StudyStepKind.fromName(json['step']) ?? StudyStepKind.note,
      excerpt: json['excerpt'] is String ? json['excerpt'] as String : '',
    );
  }
}

/// Derived cache: `conceptId → [where it was studied]`.
///
/// This is what makes "graph node → the pen-talk paragraph that taught it"
/// possible without re-reading every note: the editor writes an entry whenever
/// a note's study material is indexed (on build, and on save when blocks
/// changed). Safe to delete — it is rebuilt from the notes.
class StudyIndex {
  StudyIndex._(this._file, this._byConcept);

  final File _file;
  final Map<String, List<StudyRef>> _byConcept;
  bool _dirty = false;

  static File fileFor(String vaultRoot) {
    final normalized = vaultRoot.replaceAll(r'\', '/');
    return File('$normalized/.starry/study-index.json');
  }

  static File legacyFileFor(String vaultRoot) {
    final normalized = vaultRoot.replaceAll(r'\', '/');
    return File('$normalized/.sgline/study-index.json');
  }

  static Future<StudyIndex> load(String vaultRoot) async {
    final file = fileFor(vaultRoot);
    final legacyFile = legacyFileFor(vaultRoot);
    final source = await file.exists()
        ? file
        : (await legacyFile.exists() ? legacyFile : file);
    final byConcept = <String, List<StudyRef>>{};
    if (await source.exists()) {
      try {
        final raw = jsonDecode(await source.readAsString());
        if (raw is Map && raw['concepts'] is Map) {
          for (final entry in (raw['concepts'] as Map).entries) {
            final id = '${entry.key}';
            final list = entry.value;
            if (list is! List) continue;
            byConcept[id] = [
              for (final item in list) ?StudyRef.fromJson(item),
            ];
          }
        }
      } on FormatException {
        byConcept.clear();
      } on FileSystemException {
        byConcept.clear();
      }
    }
    return StudyIndex._(file, byConcept);
  }

  bool get isDirty => _dirty;

  int get conceptCount => _byConcept.length;

  List<StudyRef> refsFor(String conceptId) =>
      List.unmodifiable(_byConcept[conceptId] ?? const <StudyRef>[]);

  /// Replaces every entry that belongs to [notePath], then re-adds the ones
  /// this note currently has. Notes that no longer mention a concept drop it.
  void upsertNote(
    String notePath,
    String noteTitle,
    List<({String conceptId, StudyRef ref})> entries,
  ) {
    for (final key in _byConcept.keys.toList()) {
      _byConcept[key] = [
        for (final ref in _byConcept[key]!)
          if (ref.notePath != notePath) ref,
      ];
      if (_byConcept[key]!.isEmpty) _byConcept.remove(key);
    }
    for (final entry in entries) {
      final list = _byConcept.putIfAbsent(entry.conceptId, () => []);
      if (list.any(
        (ref) =>
            ref.notePath == notePath &&
            ref.blockId == entry.ref.blockId,
      )) {
        continue;
      }
      list.add(entry.ref);
    }
    _dirty = true;
  }

  Future<void> saveIfDirty() async {
    if (!_dirty) return;
    final payload = <String, Object?>{
      'v': 1,
      'concepts': {
        for (final entry in _byConcept.entries)
          if (entry.value.isNotEmpty)
            entry.key: [for (final ref in entry.value) ref.toJson()],
      },
    };
    await AtomicFile.writeString(_file, jsonEncode(payload));
    _dirty = false;
  }

  /// Every reference in a document, ready for [upsertNote].
  static List<({String conceptId, StudyRef ref})> entriesFrom(NoteDoc doc) {
    final out = <({String conceptId, StudyRef ref})>[];
    final byBlock = {for (final b in doc.blocks) b.id: b};
    for (final step in StudyBlocks.stepsFrom(doc.blocks)) {
      for (final blockId in step.blockIds) {
        final block = byBlock[blockId];
        if (block == null) continue;
        final concepts = StudyBlocks.conceptsOf(block);
        if (concepts.isEmpty) continue;
        final ref = StudyRef(
          notePath: doc.relativePath ?? '',
          noteTitle: doc.title,
          blockId: block.id,
          page: block.page,
          step: step.kind,
          excerpt: _excerpt(block),
        );
        for (final conceptId in concepts) {
          out.add((conceptId: conceptId, ref: ref));
        }
      }
    }
    return out;
  }

  static String _excerpt(NoteBlock block) {
    final source = block.source.replaceAll(RegExp(r'\s+'), ' ').trim();
    return source.length > 120 ? '${source.substring(0, 120)}…' : source;
  }
}

/// Path helper kept next to the store so callers do not rebuild it.
String studyIndexPath(String vaultRoot) =>
    p.normalize(StudyIndex.fileFor(vaultRoot).path);
