import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';

import '../../l10n/app_localizations.dart';
import 'settings_controller.dart';

class SettingsScreen extends ConsumerStatefulWidget {
  const SettingsScreen({super.key});

  @override
  ConsumerState<SettingsScreen> createState() => _SettingsScreenState();
}

class _SettingsScreenState extends ConsumerState<SettingsScreen> {
  final _vaultController = TextEditingController();
  bool _seededText = false;

  @override
  void dispose() {
    _vaultController.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final l10n = AppLocalizations.of(context);
    final settingsAsync = ref.watch(settingsProvider);
    final resolvedDir = ref.watch(vaultDirectoryProvider).value;

    return Scaffold(
      appBar: AppBar(title: Text(l10n.settings)),
      body: settingsAsync.when(
        loading: () => const Center(child: CircularProgressIndicator()),
        error: (err, _) => Center(child: Text('$err')),
        data: (settings) {
          if (!_seededText) {
            _seededText = true;
            _vaultController.text = settings.vaultPath ?? '';
          }
          return ListView(
            padding: const EdgeInsets.all(20),
            children: [
              Text(
                l10n.appearance,
                style: Theme.of(context).textTheme.titleMedium,
              ),
              const SizedBox(height: 12),
              SegmentedButton<ThemeMode>(
                segments: [
                  ButtonSegment(
                    value: ThemeMode.system,
                    label: Text(l10n.themeSystem),
                  ),
                  ButtonSegment(
                    value: ThemeMode.light,
                    label: Text(l10n.themeLight),
                  ),
                  ButtonSegment(
                    value: ThemeMode.dark,
                    label: Text(l10n.themeDark),
                  ),
                ],
                selected: {settings.themeMode},
                onSelectionChanged: (sel) => ref
                    .read(settingsProvider.notifier)
                    .setThemeMode(sel.first),
              ),
              const SizedBox(height: 12),
              SwitchListTile(
                contentPadding: EdgeInsets.zero,
                title: Text(l10n.reduceMotion),
                value: settings.reduceMotion,
                onChanged: (v) => ref
                    .read(settingsProvider.notifier)
                    .setReduceMotion(v),
              ),
              const Divider(height: 32),
              Text(
                l10n.vault,
                style: Theme.of(context).textTheme.titleMedium,
              ),
              const SizedBox(height: 8),
              Text(
                l10n.vaultHint,
                style: Theme.of(context).textTheme.bodySmall,
              ),
              if (resolvedDir != null) ...[
                const SizedBox(height: 6),
                Text(
                  resolvedDir.path,
                  style: Theme.of(context).textTheme.bodySmall?.copyWith(
                    fontFamily: 'JetBrainsMono',
                  ),
                ),
              ],
              const SizedBox(height: 12),
              TextField(
                controller: _vaultController,
                decoration: InputDecoration(
                  labelText: l10n.vaultLocation,
                  hintText: resolvedDir?.path,
                ),
              ),
              const SizedBox(height: 12),
              Wrap(
                spacing: 10,
                children: [
                  FilledButton(
                    onPressed: () async {
                      await ref
                          .read(settingsProvider.notifier)
                          .setVaultPath(_vaultController.text);
                      if (!context.mounted) return;
                      ScaffoldMessenger.of(context).showSnackBar(
                        SnackBar(content: Text(l10n.vaultSaved)),
                      );
                    },
                    child: Text(l10n.changeVault),
                  ),
                  if ((settings.vaultPath ?? '').isNotEmpty)
                    TextButton(
                      onPressed: () async {
                        _vaultController.clear();
                        await ref
                            .read(settingsProvider.notifier)
                            .setVaultPath(null);
                      },
                      child: Text(l10n.vaultReset),
                    ),
                ],
              ),
            ],
          );
        },
      ),
    );
  }
}
