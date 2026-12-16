import 'dart:convert';
import 'dart:io';

import 'package:crypto/crypto.dart';
import 'package:path/path.dart' as p;

import '../format/note_codec.dart';
import '../model/note.dart';
import 'atomic_file.dart';
import 'note_vault.dart';

/// One row in Starry's local index of open notes.
class NoteSummary {
  const NoteSummary({
    required this.id,
    required this.relativePath,
    required this.title,
    required this.tags,
    required this.pageCount,
    required this.updated,
    required this.excerpt,
    this.sglineConcepts = const [],
    this.author,
    this.hash,
  });

  final String id;
  final String relativePath;
  final String title;
  final List<String> tags;
  final int pageCount;
  final DateTime updated;
  final String excerpt;
  final List<String> sglineConcepts;
  final String? author;
  final String? hash;

  Map<String, Object?> toJson() => {
    'id': id,
    'path': relativePath,
    'title': title,
    'tags': tags,
    'pages': pageCount,
    'updated': updated.toIso8601String(),
    'excerpt': excerpt,
    if (sglineConcepts.isNotEmpty) 'concepts': sglineConcepts,
    if (author != null) 'author': author,
    if (hash != null) 'hash': hash,
  };

  static NoteSummary? fromJson(Object? json) {
    if (json is! Map) return null;
    final path = json['path'];
    final id = json['id'];
    if (path is! String || id is! String) return null;
    return NoteSummary(
      id: id,
      relativePath: path,
      title: json['title'] is String ? json['title'] as String : 'Untitled',
      tags: [
        if (json['tags'] is List)
          for (final t in json['tags'] as List)
            if (t is String) t,
      ],
      pageCount: (json['pages'] as num?)?.toInt() ?? 1,
      updated:
          DateTime.tryParse('${json['updated']}') ??
          DateTime.fromMillisecondsSinceEpoch(0),
      excerpt: json['excerpt'] is String ? json['excerpt'] as String : '',
      sglineConcepts: [
        if (json['concepts'] is List)
          for (final c in json['concepts'] as List)
            if (c is String) c,
      ],
      author: json['author'] is String ? json['author'] as String : null,
      hash: json['hash'] is String ? json['hash'] as String : null,
    );
  }
}

/// On-disk derived cache for the configured open-note vault.
class VaultIndex {
  VaultIndex(this.vault);

  final NoteVault vault;
  final Map<String, NoteSummary> _byPath = {};

  List<NoteSummary> get notes {
    final list = _byPath.values.toList()
      ..sort((a, b) => b.updated.compareTo(a.updated));
    return list;
  }

  File get _indexFile =>
      File(p.join(vault.root.path, NoteVault.starryMetaDir, 'index.json'));

  Future<List<NoteSummary>> refresh({bool force = false}) async {
    final folders = await vault.listNoteFolders();
    final seen = <String>{};
    for (final folder in folders) {
      seen.add(folder);
      final file = await vault.noteFileFor(folder);
      final stat = await file.stat();
      final previous = _byPath[folder];
      final stamp = '${stat.modified.millisecondsSinceEpoch}:${stat.size}';
      final nextHash = _hashOf(stamp);
      if (!force && previous != null && previous.hash == nextHash) {
        continue;
      }
      try {
        final text = await file.readAsString();
        final doc = NoteCodec.decode(text, path: folder);
        _byPath[folder] = NoteSummary(
          id: doc.id,
          relativePath: folder,
          title: doc.title,
          tags: doc.tags,
          pageCount: doc.pages.length,
          updated: doc.updated,
          excerpt: _excerpt(doc),
          sglineConcepts: doc.sgline?.concepts ?? const [],
          author: doc.author,
          hash: nextHash,
        );
      } on NoteFormatException {
        _byPath.remove(folder);
      } on FileSystemException {
        _byPath.remove(folder);
      }
    }
    _byPath.removeWhere((path, _) => !seen.contains(path));
    await _persist();
    return notes;
  }

  String _hashOf(String stamp) =>
      sha1.convert(utf8.encode(stamp)).toString().substring(0, 12);

  String _excerpt(NoteDoc doc) {
    for (final block in doc.blocks) {
      final text = block.source.replaceAll(RegExp(r'\s+'), ' ').trim();
      if (text.isNotEmpty) {
        return text.length > 180 ? '${text.substring(0, 180)}…' : text;
      }
    }
    final loose = doc.looseMarkdown.replaceAll(RegExp(r'\s+'), ' ').trim();
    return loose.length > 180 ? '${loose.substring(0, 180)}…' : loose;
  }

  Future<void> _persist() async {
    if (!await vault.root.exists()) return;
    await AtomicFile.writeJson(_indexFile, {
      'v': 1,
      'notes': [for (final n in notes) n.toJson()],
    });
  }

  Future<void> loadCache() async {
    if (!await _indexFile.exists()) return;
    try {
      final raw = jsonDecode(await _indexFile.readAsString());
      if (raw is! Map || raw['notes'] is! List) return;
      for (final item in raw['notes'] as List) {
        final summary = NoteSummary.fromJson(item);
        if (summary != null) _byPath[summary.relativePath] = summary;
      }
    } on FormatException {
      _byPath.clear();
    } on FileSystemException {
      _byPath.clear();
    }
  }
}
