import 'dart:convert';

import 'package:flutter/material.dart';

class StarrySettings {
  const StarrySettings({
    this.themeMode = ThemeMode.system,
    this.vaultPath,
    this.reduceMotion = false,
  });

  final ThemeMode themeMode;

  /// Optional folder path pointing at an SGline open-note vault.
  final String? vaultPath;
  final bool reduceMotion;

  StarrySettings copyWith({
    ThemeMode? themeMode,
    String? vaultPath,
    bool clearVaultPath = false,
    bool? reduceMotion,
  }) => StarrySettings(
    themeMode: themeMode ?? this.themeMode,
    vaultPath: clearVaultPath ? null : (vaultPath ?? this.vaultPath),
    reduceMotion: reduceMotion ?? this.reduceMotion,
  );

  Map<String, Object?> toJson() => {
    'theme': themeMode.name,
    'vault': vaultPath,
    'reduceMotion': reduceMotion,
  };

  static StarrySettings fromJson(Map<String, Object?> json) {
    var mode = ThemeMode.system;
    for (final m in ThemeMode.values) {
      if (m.name == json['theme']) mode = m;
    }
    return StarrySettings(
      themeMode: mode,
      vaultPath: json['vault'] as String?,
      reduceMotion: json['reduceMotion'] as bool? ?? false,
    );
  }

  String encode() => jsonEncode(toJson());

  static StarrySettings decode(String? raw) {
    if (raw == null || raw.isEmpty) return const StarrySettings();
    try {
      final json = jsonDecode(raw);
      if (json is Map) return fromJson(json.cast<String, Object?>());
    } on FormatException {
      // fall back to defaults
    } on TypeError {
      // fall back to defaults
    }
    return const StarrySettings();
  }
}
