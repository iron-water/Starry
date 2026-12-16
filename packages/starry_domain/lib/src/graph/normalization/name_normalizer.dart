/// 名称规范化 —— 对应任务书 §7.2 Step 2 实体规范化。
///
/// 目标：让「群」「Group」「群的定义」这类写法映射到同一规范键，
/// 作为别名索引与去重的底层键。注意只产出规范键，不做语义判断。
class NameNormalizer {
  NameNormalizer._();

  /// 中英文常见的非语义后缀/包装词，命中则剥除。
  static const List<String> _suffixPatterns = [
    '的定义', '的定理', '的引理', '定理', '引理', '推论', '定义',
    '性质',
  ];

  static const List<String> _prefixPatterns = ['the '];

  /// 常见中英文同义映射（谨慎扩充，只收录真正同义写法）。
  static const Map<String, String> _synonyms = {
    'group': '群',
    'abeliangroup': '交换群',
    'commutativegroup': '交换群',
    'subgroup': '子群',
    'normalsubgroup': '正规子群',
    'quotientgroup': '商群',
    'factorgroup': '商群',
    'cyclicgroup': '循环群',
    'homomorphism': '同态',
    'coset': '陪集',
    'lagrangestheorem': '拉格朗日定理',
  };

  /// 规范化：小写 → 去空白/标点 → 剥除非语义包装 → 同义映射。
  ///
  /// 只用于生成索引键；节点 canonicalName 保留原始中文名。
  /// [applySynonyms] 为 false 时跳过同义映射（搜索双键匹配用）。
  static String normalize(String input, {bool applySynonyms = true}) {
    var s = input.trim().toLowerCase();
    // 前缀判断必须在去空格前完成，否则“the Group”会变成“thegroup”。
    for (final p in _prefixPatterns) {
      if (s.startsWith(p)) s = s.substring(p.length);
    }
    // 移除空白与常见标点/TeX 装饰
    s = s.replaceAll(RegExp(r'[\s\-_*·、，,。.:：;；()（）\[\]{}|"“”′`\$^~]+'), '');

    var changed = true;
    while (changed) {
      changed = false;
      for (final suffix in _suffixPatterns) {
        if (s.length > suffix.length && s.endsWith(suffix)) {
          s = s.substring(0, s.length - suffix.length);
          changed = true;
        }
      }
    }

    return applySynonyms ? (_synonyms[s] ?? s) : s;
  }

  /// 判定两个名称是否指向「同一个规范键」。
  static bool equivalentName(String a, String b) =>
      normalize(a) == normalize(b);
}
