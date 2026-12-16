/// Phase 1 图谱引擎语义测试 —— 对应任务书 §14.1。
///
/// 覆盖：别名去重、等价合并、不等价共存、约定标签、多前置、
/// 方向不变、自环禁止、related 反向去重、命题条件完整性、扩图幂等。

library;

import 'dart:io';


import 'package:test/test.dart';

import 'package:starry_domain/src/data/seed_loader.dart';

import 'package:starry_domain/src/expansion/graph_merge.dart';

import 'package:starry_domain/src/graph/edge.dart';

import 'package:starry_domain/src/graph/graph.dart';

import 'package:starry_domain/src/graph/node.dart';

import 'package:starry_domain/src/graph/normalization/name_normalizer.dart';

import 'package:starry_domain/src/graph/traversal.dart';

import 'package:starry_domain/src/graph/validation/graph_validator.dart';

KnowledgeGraph loadSeed() {
  final text =
      File('assets/seed/group_theory_v1.json').readAsStringSync();
  return const SeedParser().parse(text);
}

GraphNode fakeNode(
  String id,
  String name, {
  NodeType type = NodeType.definition,
  List<String> aliases = const [],
  String context = '',
  ConventionTag convention = ConventionTag.standard,
  List<String> assumptions = const [],
  List<String> conclusions = const [],
  String formal = 'formal',
}) {
  final now = DateTime.utc(2025);
  return GraphNode(
    id: id,
    type: type,
    canonicalName: name,
    aliases: aliases,
    context: context,
    conventionTag: convention,
    assumptions: assumptions,
    conclusions: conclusions,
    formalContent: formal,
    createdAt: now,
    updatedAt: now,
  );
}

void main() {
  group('seed graph', () {
    test('loads 23 nodes / 46 edges and passes full validation', () {
      final g = loadSeed();
      expect(g.nodeCount, 23);
      expect(g.edgeCount, 46);
      final report = const GraphValidator().validate(g);
      expect(report.isValid, isTrue,
          reason: report.issues.join('\n'));
    });

    test('propositions carry full assumptions & conclusions', () {
      final g = loadSeed();
      for (final n in g.nodes.values) {
        if (n.type == NodeType.proposition) {
          expect(n.assumptions, isNotEmpty, reason: n.id);
          expect(n.conclusions, isNotEmpty, reason: n.id);
          expect(n.formalContent.trim(), isNotEmpty, reason: n.id);
        }
      }
    });

    test('Lagrange theorem keeps finiteness assumption', () {
      final g = loadSeed();
      final lag = g.nodeById('gp03')!;
      expect(lag.assumptions.join(), contains('有限群'));
      expect(lag.conclusions.join(), contains('整除'));
    });
  });

  group('traversal (§8.4 acceptance)', () {
    test('从「群」反向探索基础概念', () {
      final g = loadSeed();
      final pre = g.prerequisitesOf('gd06').map((n) => n.canonicalName);
      expect(pre, containsAll(['二元运算', '结合律', '单位元', '逆元']));
    });

    test('从「群」正向探索子群/交换群/循环群，再深入到正规子群/商群', () {
      final g = loadSeed();
      final succ = g.successorsOf('gd06').map((n) => n.canonicalName);
      expect(succ, containsAll(['子群', '交换群', '循环群']));
      expect(g.successorsOf('gd08').map((n) => n.id), contains('gd10'));
      expect(g.successorsOf('gd10').map((n) => n.id), contains('gd11'));
    });

    test('通过 related 关联发现拉格朗日定理', () {
      final g = loadSeed();
      expect(g.relatedOf('gd09').map((n) => n.id), contains('gp03'));
      expect(g.relatedOf('gp03').map((n) => n.id), contains('gd09'));
    });

    test('沿命题依赖链：Lagrange → 阶整除 → 素数阶循环', () {
      final g = loadSeed();
      final t = GraphTraversal(g);
      expect(g.successorsOf('gp03').map((n) => n.id), contains('gp04'));
      expect(g.successorsOf('gp04').map((n) => n.id), contains('gp05'));
      final down = t.downstream('gp03', maxDepth: 3);
      expect(down.nodes.map((n) => n.id), containsAll(['gp04', 'gp05']));
    });

    test('多前置汇入同一节点：群有 4 个前置，商群有 3 个前置', () {
      final g = loadSeed();
      expect(g.prerequisitesOf('gd06'), hasLength(4));
      expect(g.prerequisitesOf('gd11').map((n) => n.id),
          containsAll(['gd10', 'gd09', 'gd06']));
    });

    test('聚焦变化不反转 dependency 方向', () {
      final g = loadSeed();
      // 从「商群」视角看，正规子群仍是其前置（边方向不变）
      expect(g.prerequisitesOf('gd11').map((n) => n.id), contains('gd10'));
      expect(g.successorsOf('gd10').map((n) => n.id), contains('gd11'));
      // upstream 遍历时边对象本身仍是 gd10→gd11
      final up = GraphTraversal(g).upstream('gd11', maxDepth: 2);
      final edge = up.edges.firstWhere(
          (e) => e.type == EdgeType.dependency && e.targetNodeId == 'gd11' && e.sourceNodeId == 'gd10');
      expect(edge.sourceNodeId, 'gd10');
      expect(edge.targetNodeId, 'gd11');
    });
  });

  group('dedup & normalization', () {
    test('别名命中不生成副本：Group / 群 / 群的定义 → 同一节点', () {
      final g = loadSeed();
      final byAlias = g.resolve('Group');
      expect(byAlias?.id, 'gd06');
      expect(g.resolve('群的定义')?.id, 'gd06');
      expect(g.resolve('拉格朗日定理')?.id, 'gp03');
      expect(g.resolve("Lagrange's theorem")?.id, 'gp03');
    });

    test('mergeOrInsert 合并别名而非建副本', () {
      final g = KnowledgeGraph();
      final merger = GraphMerger(g);
      merger.merge(candidateNodes: [
        fakeNode('x1', '群', aliases: ['Group']),
      ]);
      final r2 = merger.merge(candidateNodes: [
        fakeNode('x2', '群', aliases: ['群结构']),
      ]);
      expect(g.nodeCount, 1);
      expect(r2.reusedNodes.single.id, 'x1');
      expect(g.nodeById('x1')!.aliases, containsAll(['Group', '群结构']));
    });

    test('不等价同名定义可共存（不同约定）', () {
      final g = KnowledgeGraph();
      final merger = GraphMerger(g);
      merger.merge(candidateNodes: [
        fakeNode('ringA', '环',
            context: '含乘法单位元', convention: ConventionTag.standard),
        fakeNode('ringB', '环',
            context: '不要求乘法单位元',
            convention: ConventionTag.nonstandard),
      ]);
      expect(g.nodeCount, 2); // 同名不同约定 ⇒ 共存
    });

    test('非标准约定的节点带正确 conventionTag', () {
      final n = fakeNode('r', '环',
          context: '不要求乘法单位元',
          convention: ConventionTag.nonstandard);
      expect(n.conventionTag, ConventionTag.nonstandard);
    });
  });

  group('validation rules', () {
    test('拒绝自环', () {
      final g = loadSeed();
      final now = DateTime.utc(2025);
      expect(
        () => g.upsertEdge(GraphEdge(
          id: 'bad', sourceNodeId: 'gd06', targetNodeId: 'gd06',
          type: EdgeType.dependency, explanation: 'x', createdAt: now,
        )),
        throwsArgumentError,
      );
    });

    test('related 边反向存储被识别为重复', () {
      final g = loadSeed();
      expect(g.findRelation(EdgeType.related, 'gp03', 'gd09'), isNotNull);
      expect(g.findRelation(EdgeType.related, 'gd09', 'gp03'), isNotNull);
      // 尝试反向重复加入
      final merger = GraphMerger(g);
      final res = merger.merge(candidateEdges: [
        const CandidateEdge(
          id: 'dup1', sourceRef: 'gp03', targetRef: 'gd09',
          type: EdgeType.related, explanation: 'repeat',
        ),
      ]);
      expect(res.skippedEdges, hasLength(1));
      expect(g.edgeCount, 46);
    });

    test('禁止 proposition → definition 有向依赖', () {
      final g = loadSeed();
      final merger = GraphMerger(g);
      final res = merger.merge(candidateEdges: [
        const CandidateEdge(
          id: 'bad2', sourceRef: 'gp03', targetRef: 'gd09',
          type: EdgeType.dependency, explanation: 'illegal direction',
        ),
      ]);
      expect(res.hasErrors, isTrue);
      expect(res.addedEdges, isEmpty);
    });

    test('缺少条件的命题候选被拒绝', () {
      final g = KnowledgeGraph();
      final merger = GraphMerger(g);
      final res = merger.merge(candidateNodes: [
        fakeNode('p', '某定理', type: NodeType.proposition, formal: 'x'),
      ]);
      expect(res.hasErrors, isTrue);
      expect(g.nodeCount, 0);
    });
  });

  group('idempotent expansion (§7.2 Step 7)', () {
    test('重复合并同一批候选不产生副本节点或重复边', () {
      final g = loadSeed();
      final merger = GraphMerger(g);
      final now = DateTime.utc(2025);

      List<GraphNode> candidates() => [
            fakeNode('new1', '中心化子', aliases: ['centralizer']),
            fakeNode('gd06', '群'), // 已存在 → 复用
          ];
      List<CandidateEdge> edgeCandidates() => [
            const CandidateEdge(
              id: 'nx1', sourceRef: '中心化子', targetRef: '群',
              type: EdgeType.dependency, explanation: '中心化子是群的子结构。',
            ),
            const CandidateEdge(
              id: 'nx2', sourceRef: '群', targetRef: '子群',
              type: EdgeType.dependency, explanation: '已存在关系 → skip',
            ),
          ];

      final r1 = merger.merge(
          candidateNodes: candidates(), candidateEdges: edgeCandidates(), now: now);
      expect(r1.addedNodes.single.canonicalName, '中心化子');
      expect(r1.reusedNodes.single.id, 'gd06');
      expect(r1.addedEdges, hasLength(1));
      expect(r1.skippedEdges, hasLength(1)); // 群→子群已存在
      final count1 = g.nodeCount;
      final edges1 = g.edgeCount;

      final r2 = merger.merge(
          candidateNodes: candidates(), candidateEdges: edgeCandidates(), now: now);
      expect(r2.addedNodes, isEmpty);
      expect(r2.addedEdges, isEmpty);
      expect(r2.skippedEdges, hasLength(2));
      expect(g.nodeCount, count1);
      expect(g.edgeCount, edges1);
    });
  });

  group('serialization', () {
    test('toJson → fromJson 往返保持一致', () {
      final g = loadSeed();
      final g2 = KnowledgeGraph.fromJson(g.toJson());
      expect(g2.nodeCount, g.nodeCount);
      expect(g2.edgeCount, g.edgeCount);
      expect(g2.prerequisitesOf('gd06'), hasLength(4));
      expect(g2.resolve("Lagrange's theorem")?.id, 'gp03');
    });
  });

  group('search & resolution', () {
    test('模糊搜索命中规范名与别名', () {
      final g = loadSeed();
      expect(g.search('拉格').first.id, 'gp03');
      expect(g.search('cyclic').first.id, 'gd13');
      expect(g.search('商群').first.id, 'gd11');
    });

    test('normalizer strips non-semantic suffixes', () {
      expect(NameNormalizer.normalize('群的定义'),
          NameNormalizer.normalize('群'));
      expect(NameNormalizer.normalize('Group'), '群');
    });
  });
}
