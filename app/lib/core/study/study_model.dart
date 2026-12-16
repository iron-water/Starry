/// 学习流程（自由笔谈）的块级元数据。
///
/// 不新增 block kind：学习步骤仍然是普通 text/math block，只是锚点里多了
/// `study` 与 `concepts` 两个键。任何不认识它们的 Markdown 编辑器仍然正常
/// 渲染正文（遵循开放 `note.md` 块锚点的向后兼容约定）。
library;

import '../model/block.dart';

/// 一个大学生的学习动作。
enum StudyStepKind {
  /// 记笔记：概念的定义/定理原文。
  note,

  /// 生成例题：一道题 + 解答。
  example,

  /// 自测：学生自己写的答案（或 AI 出的题）。
  selfTest,

  /// 错题复盘：对做错的题重做/订正。
  review;

  static StudyStepKind? fromName(Object? name) {
    for (final kind in StudyStepKind.values) {
      if (kind.name == name) return kind;
    }
    return null;
  }

  String get labelZh => switch (this) {
    StudyStepKind.note => '笔记',
    StudyStepKind.example => '例题',
    StudyStepKind.selfTest => '自测',
    StudyStepKind.review => '复盘',
  };
}

/// 一次学习步骤在笔记中的登记信息。
class StudyStep {
  const StudyStep({
    required this.kind,
    required this.blockIds,
    this.turn,
    this.topic = '',
    this.answered = false,
    this.correct,
  });

  final StudyStepKind kind;

  /// 属于这一步的所有 block id（一轮 AI 回答可能拆成多个 block）。
  final List<String> blockIds;

  /// 关联的笔谈轮次；手写笔记没有轮次，为 null。
  final int? turn;

  /// 主题标签，例如 `coset`；知识图抽取时用名称，不用这个键。
  final String topic;

  /// 自测步骤是否已经写过答案。
  final bool answered;

  /// 复盘步骤的结论：true = 已订正，false = 仍有问题，null = 未判定。
  final bool? correct;

  bool get isQuestion =>
      kind == StudyStepKind.example || kind == StudyStepKind.selfTest;

  Map<String, Object?> toJson() => {
    'kind': kind.name,
    if (turn != null) 'turn': turn,
    if (topic.isNotEmpty) 'topic': topic,
    if (answered) 'answered': true,
    if (correct != null) 'correct': correct,
  };

  static StudyStepKind? kindOf(NoteBlock block) {
    final raw = block.extra['study'];
    if (raw is Map) {
      return StudyStepKind.fromName(raw['kind']);
    }
    // 手写/纯文本兼容：`study: example` 这样的字符串也认。
    if (raw is String) return StudyStepKind.fromName(raw);
    return null;
  }
}

/// 读取与写入块上的学习元数据。
abstract final class StudyBlocks {
  static const studyKey = 'study';
  static const conceptsKey = 'concepts';

  /// 这一步涉及的概念 id（由抽取器或用户写入）。
  static List<String> conceptsOf(NoteBlock block) {
    final raw = block.extra[conceptsKey];
    if (raw is List) {
      return [
        for (final item in raw)
          if (item is String && item.trim().isNotEmpty) item.trim(),
      ];
    }
    if (raw is String && raw.trim().isNotEmpty) {
      return [
        for (final part in raw.split(RegExp(r'[,;\s]+')))
          if (part.trim().isNotEmpty) part.trim(),
      ];
    }
    return const [];
  }

  static StudyStepKind? kindOf(NoteBlock block) => StudyStep.kindOf(block);

  /// 给块打上学习步骤标记，返回新块（不可变模型）。
  static NoteBlock tag(
    NoteBlock block, {
    required StudyStepKind kind,
    int? turn,
    String topic = '',
    Iterable<String> concepts = const [],
  }) {
    final meta = <String, Object?>{...?_map(block.extra[studyKey])};
    meta['kind'] = kind.name;
    if (turn != null) {
      meta['turn'] = turn;
    } else {
      meta.remove('turn');
    }
    if (topic.isNotEmpty) {
      meta['topic'] = topic;
    }
    final list = concepts.map((e) => e.trim()).where((e) => e.isNotEmpty).toSet().toList()
      ..sort();
    final extra = <String, Object?>{...block.extra, studyKey: meta};
    if (list.isNotEmpty) extra[conceptsKey] = list;
    return _rebuild(block, extra);
  }

  /// 只写概念引用，不动 study 标记。
  static NoteBlock withConcepts(NoteBlock block, Iterable<String> concepts) {
    final list = concepts.map((e) => e.trim()).where((e) => e.isNotEmpty).toSet().toList()
      ..sort();
    if (list.isEmpty) return block;
    final extra = <String, Object?>{...block.extra, conceptsKey: list};
    return _rebuild(block, extra);
  }

  /// 收集所有带 `study` 标记的块，按 (page, y) 排序后聚合成步骤。
  static List<StudyStep> stepsFrom(Iterable<NoteBlock> blocks) {
    final ordered = blocks
        .where((b) => StudyStep.kindOf(b) != null)
        .toList()
      ..sort((a, b) {
        if (a.page != b.page) return a.page.compareTo(b.page);
        return a.rect.y.compareTo(b.rect.y);
      });

    final steps = <StudyStep>[];
    for (final block in ordered) {
      final kind = StudyStep.kindOf(block)!;
      final turn = _intOf(block.extra[studyKey]);
      final topic = _stringOf(block.extra[studyKey], 'topic');
      // 同一轮笔谈（同 kind + 同 turn）视为一步；无 turn 的按块聚合成一步一组。
      final existing = steps.indexWhere(
        (s) => s.kind == kind && s.turn == turn && s.topic == topic,
      );
      if (existing >= 0) {
        final step = steps[existing];
        steps[existing] = StudyStep(
          kind: step.kind,
          blockIds: [...step.blockIds, block.id],
          turn: step.turn,
          topic: step.topic,
          answered: step.answered || _boolOf(block.extra[studyKey], 'answered'),
          correct: _boolNullableOf(block.extra[studyKey], 'correct'),
        );
        continue;
      }
      steps.add(
        StudyStep(
          kind: kind,
          blockIds: [block.id],
          turn: turn,
          topic: topic,
          answered: _boolOf(block.extra[studyKey], 'answered'),
          correct: _boolNullableOf(block.extra[studyKey], 'correct'),
        ),
      );
    }
    return steps;
  }

  /// 学习流程的完成度：四类动作各有多少步。
  static Map<StudyStepKind, int> tally(Iterable<NoteBlock> blocks) {
    final counts = <StudyStepKind, int>{for (final k in StudyStepKind.values) k: 0};
    for (final step in stepsFrom(blocks)) {
      counts[step.kind] = (counts[step.kind] ?? 0) + 1;
    }
    return counts;
  }

  static Map<String, Object?>? _map(Object? raw) =>
      raw is Map ? raw.cast<String, Object?>() : null;

  static int? _intOf(Object? raw) {
    final map = _map(raw);
    final value = map?['turn'];
    if (value is num) return value.toInt();
    if (value is String) return int.tryParse(value);
    return null;
  }

  static String _stringOf(Object? raw, String key) {
    final value = _map(raw)?[key];
    return value is String ? value : '';
  }

  static bool _boolOf(Object? raw, String key) => _map(raw)?[key] == true;

  static bool? _boolNullableOf(Object? raw, String key) {
    final value = _map(raw)?[key];
    return value is bool ? value : null;
  }

  static NoteBlock _rebuild(NoteBlock block, Map<String, Object?> extra) =>
      switch (block) {
        TextBlock() => TextBlock(
          id: block.id,
          page: block.page,
          rect: block.rect,
          markdown: block.markdown,
          fontSize: block.fontSize,
          extra: extra,
        ),
        MathBlock() => MathBlock(
          id: block.id,
          page: block.page,
          rect: block.rect,
          latex: block.latex,
          display: block.display,
          fontSize: block.fontSize,
          confidence: block.confidence,
          model: block.model,
          extra: extra,
        ),
        ConceptBlock() => ConceptBlock(
          id: block.id,
          page: block.page,
          rect: block.rect,
          conceptId: block.conceptId,
          label: block.label,
          extra: extra,
        ),
      };
}
