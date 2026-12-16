import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:path/path.dart' as p;
import 'package:path_provider/path_provider.dart';
import 'package:shared_preferences/shared_preferences.dart';

import '../../core/vault/note_vault.dart';
import 'starry_settings.dart';

const _prefsKey = 'starry.settings.v1';

final prefsProvider = FutureProvider<SharedPreferences>((ref) async {
  return SharedPreferences.getInstance();
});

final settingsProvider =
    AsyncNotifierProvider<SettingsController, StarrySettings>(
      SettingsController.new,
    );

class SettingsController extends AsyncNotifier<StarrySettings> {
  SharedPreferences? _prefs;

  @override
  Future<StarrySettings> build() async {
    _prefs = await ref.watch(prefsProvider.future);
    return StarrySettings.decode(_prefs!.getString(_prefsKey));
  }

  StarrySettings get _current => state.value ?? const StarrySettings();

  Future<void> _update(StarrySettings next) async {
    state = AsyncData(next);
    await _prefs?.setString(_prefsKey, next.encode());
  }

  Future<void> setThemeMode(ThemeMode mode) =>
      _update(_current.copyWith(themeMode: mode));

  Future<void> setReduceMotion(bool value) =>
      _update(_current.copyWith(reduceMotion: value));

  Future<void> setVaultPath(String? path) => _update(
    path == null || path.trim().isEmpty
        ? _current.copyWith(clearVaultPath: true)
        : _current.copyWith(vaultPath: path.trim()),
  );
}

/// Resolves the open-note vault when configured or falls back to the user's
/// local `SGline` / `Starry` documents folder when it exists.
final vaultDirectoryProvider = FutureProvider<Directory>((ref) async {
  final settings = await ref.watch(settingsProvider.future);
  final configured = settings.vaultPath;
  if (configured != null && configured.isNotEmpty) {
    return Directory(configured);
  }
  final docs = await getApplicationDocumentsDirectory();
  final sglineDefault = Directory(p.join(docs.path, 'SGline'));
  if (await sglineDefault.exists()) return sglineDefault;
  final starryDefault = Directory(p.join(docs.path, 'Starry'));
  await starryDefault.create(recursive: true);
  return starryDefault;
});

final vaultProvider = FutureProvider<NoteVault?>((ref) async {
  final dir = await ref.watch(vaultDirectoryProvider.future);
  if (!await dir.exists()) return null;
  return NoteVault(dir);
});
