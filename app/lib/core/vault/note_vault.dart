import 'dart:io';

import 'package:path/path.dart' as p;

import '../format/note_codec.dart';
import '../model/note.dart';
import 'atomic_file.dart';
import 'vault_paths.dart';

class VaultException implements Exception {
  VaultException(this.message);

  final String message;

  @override
  String toString() => 'VaultException: $message';
}

/// Read-mostly bridge for an open-file note vault (`note.md` folders).
///
/// Starry reads notes written by SGline (or any Markdown editor using the same
/// open format) and writes concept metadata (`sgline.concepts` frontmatter and
/// block `concepts`) without touching `ink/*.ink.json` sidecars or assets.
class NoteVault {
  NoteVault(this.root);

  final Directory root;

  static const starryMetaDir = '.starry';

  Future<List<String>> listNoteFolders() async {
    final out = <String>[];
    if (!await root.exists()) return out;
    await for (final entity in root.list(recursive: true, followLinks: false)) {
      if (entity is! File || p.basename(entity.path) != VaultPaths.noteFile) {
        continue;
      }
      final folder = p.dirname(entity.path);
      final relative = p
          .relative(folder, from: root.path)
          .replaceAll(r'\', '/');
      if (relative.startsWith('.')) continue;
      final segments = relative.split('/');
      if (segments.contains(VaultPaths.metaDir) ||
          segments.contains(starryMetaDir)) {
        continue;
      }
      out.add(relative);
    }
    out.sort();
    return out;
  }

  Future<File> noteFileFor(String relativeFolder) async {
    if (!VaultPaths.isSafeRelativePath(relativeFolder)) {
      throw VaultException('unsafe note folder: $relativeFolder');
    }
    return File(
      p.joinAll([
        root.path,
        ...relativeFolder.split('/'),
        VaultPaths.noteFile,
      ]),
    );
  }

  Future<void> _rejectLinks(String relativeFolder, String fileName) async {
    var cursor = root.path;
    for (final segment in [...relativeFolder.split('/'), fileName]) {
      cursor = p.join(cursor, segment);
      if (await FileSystemEntity.isLink(cursor)) {
        throw VaultException('refusing symlink path: $relativeFolder/$fileName');
      }
    }
  }

  Future<NoteDoc> read(String relativeFolder) async {
    final file = await noteFileFor(relativeFolder);
    await _rejectLinks(relativeFolder, VaultPaths.noteFile);
    if (!await file.exists()) {
      throw VaultException('note not found: $relativeFolder');
    }
    final text = await file.readAsString();
    return NoteCodec.decode(text, path: relativeFolder)
        .copyWith(relativePath: relativeFolder);
  }

  Future<List<NoteDoc>> readAll() async {
    final folders = await listNoteFolders();
    final out = <NoteDoc>[];
    for (final folder in folders) {
      try {
        out.add(await read(folder));
      } on NoteFormatException {
        // Skip malformed or newer-format notes rather than failing the vault.
      } on FileSystemException {
        // Ignore transient unreadable entries.
      } on VaultException {
        // Skip unsafe paths.
      }
    }
    return out;
  }

  /// Writes updated `sgline.concepts` (and optional block concept metadata)
  /// back into `note.md`, preserving pages, ink paths, and unknown frontmatter.
  Future<NoteDoc> writeNoteMetadata(NoteDoc doc) async {
    final folder = doc.relativePath;
    if (folder == null || folder.isEmpty) {
      throw VaultException('note has no relativePath');
    }
    final file = await noteFileFor(folder);
    await _rejectLinks(folder, VaultPaths.noteFile);
    final updated = doc.copyWith(updated: DateTime.now().toUtc());
    await AtomicFile.writeString(file, NoteCodec.encode(updated));
    return updated;
  }
}
