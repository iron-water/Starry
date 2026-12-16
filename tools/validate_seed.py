#!/usr/bin/env python3
"""离线验证 assets/seed/group_theory_v1.json 的图语义 + 引擎行为镜像。

环境无 Dart SDK 时，本脚本复刻 GraphValidator / NodeDeduplicator /
GraphMerger / GraphTraversal 的核心规则，对种子数据（唯一事实源）做
独立校验，并用内存图模拟 Dart 引擎的合并/遍历行为。

检查项（对应任务书 §14.1 与 §8.4）：
  A. 图结构：端点存在、无自环、无重复边（related 含反向）、无 prop→def 依赖
  B. 命题完整性：assumptions + conclusions + formalContent 非空
  C. 别名规范键无冲突
  D. 验收遍历：群的前后向探索、related 关联、命题依赖链
  E. 引擎镜像：别名去重、不等价共存、幂等扩图、方向不反转
"""
import json
import re
import sys

SEED = "assets/seed/group_theory_v1.json"

_SUFFIXES = ["的定义", "的定理", "的引理", "定理", "引理", "推论", "定义", "性质"]
_SYNONYMS = {
    "group": "群", "abeliangroup": "交换群", "commutativegroup": "交换群",
    "subgroup": "子群", "normalsubgroup": "正规子群",
    "quotientgroup": "商群", "factorgroup": "商群",
    "cyclicgroup": "循环群", "homomorphism": "同态", "coset": "陪集",
    "lagrangestheorem": "拉格朗日定理",
}


def normalize(s: str, synonyms: bool = True) -> str:
    s = s.strip().lower()
    if s.startswith("the "):
        s = s[4:]
    s = re.sub(r"[\s\-_*·、，,。.:：;；()（）\[\]{}|\"“”′`\$^~]+", "", s)
    changed = True
    while changed:
        changed = False
        for suf in _SUFFIXES:
            if len(s) > len(suf) and s.endswith(suf):
                s = s[: -len(suf)]
                changed = True
    return _SYNONYMS.get(s, s) if synonyms else s


class MiniGraph:
    """KnowledgeGraph 行为镜像。"""

    def __init__(self):
        self.nodes: dict[str, dict] = {}
        self.edges: dict[str, dict] = {}
        self.alias_index: dict[str, str] = {}

    def upsert_node(self, n: dict):
        self.nodes[n["id"]] = n
        self.alias_index = {k: v for k, v in self.alias_index.items() if v != n["id"]}
        names = {n["canonicalName"], n.get("displayName") or "", *n.get("aliases", [])}
        for name in names:
            if name:
                self.alias_index[normalize(name)] = n["id"]

    def upsert_edge(self, e: dict):
        if e["source"] == e["target"]:
            raise ValueError("self-loop")
        self.edges[e["id"]] = e

    def resolve(self, name_or_id: str):
        if name_or_id in self.nodes:
            return self.nodes[name_or_id]
        nid = self.alias_index.get(normalize(name_or_id))
        return self.nodes.get(nid) if nid else None

    def prereqs(self, nid):
        return [self.nodes[e["source"]] for e in self.edges.values()
                if e["type"] == "dependency" and e["target"] == nid]

    def succs(self, nid):
        return [self.nodes[e["target"]] for e in self.edges.values()
                if e["type"] == "dependency" and e["source"] == nid]

    def related(self, nid):
        out = []
        for e in self.edges.values():
            if e["type"] != "related":
                continue
            if e["source"] == nid:
                out.append(self.nodes[e["target"]])
            elif e["target"] == nid:
                out.append(self.nodes[e["source"]])
        return out

    def has_relation(self, typ, s, t):
        for e in self.edges.values():
            if e["type"] != typ:
                continue
            if typ == "dependency" and e["source"] == s and e["target"] == t:
                return True
            if typ == "related" and {e["source"], e["target"]} == {s, t}:
                return True
        return False

    def find_equiv(self, cand):
        key = normalize(cand["canonicalName"])
        for n in self.nodes.values():
            if (n["type"] != cand["type"] or n.get("context", "") != cand.get("context", "")
                    or n.get("conventionTag", "standard") != cand.get("conventionTag", "standard")):
                continue
            if normalize(n["canonicalName"]) == key:
                return n
            for a in n.get("aliases", []):
                if normalize(a) == key:
                    return n
        return None

    def merge_or_insert(self, cand):
        ex = self.find_equiv(cand)
        if ex is None:
            self.upsert_node(cand)
            return ex, False
        merged = dict(ex)
        merged["aliases"] = sorted(
            {*ex.get("aliases", []), *cand.get("aliases", []), cand["canonicalName"]}
            - {ex["canonicalName"]})
        self.upsert_node(merged)
        return merged, True

    def merge(self, nodes=(), edges=()):
        ref_map, added_n, reused_n, added_e, skipped_e, errs = {}, [], [], [], [], []
        for c in nodes:
            if c["type"] == "proposition" and (not c.get("assumptions") or not c.get("conclusions")):
                errs.append(f"prop {c['id']} missing fields")
                continue
            before = set(self.nodes)
            ex, _ = self.merge_or_insert(c)
            node = self.nodes[ex["id"] if ex else c["id"]]
            (added_n if node["id"] in self.nodes and node["id"] not in before
             else reused_n).append(node)
            ref_map[c["id"]] = node["id"]
            for nm in {c["canonicalName"], *c.get("aliases", [])}:
                ref_map[nm] = node["id"]
        for ce in edges:
            s = ref_map.get(ce["source"]) or (self.resolve(ce["source"]) or {}).get("id")
            t = ref_map.get(ce["target"]) or (self.resolve(ce["target"]) or {}).get("id")
            if not s or not t:
                errs.append(f"edge {ce['id']} unresolved")
                continue
            if ce["type"] == "dependency" and \
                    self.nodes[s]["type"] == "proposition" and self.nodes[t]["type"] == "definition":
                errs.append(f"edge {ce['id']}: prop→def forbidden")
                continue
            if self.has_relation(ce["type"], s, t):
                skipped_e.append(ce)
                continue
            self.upsert_edge({**ce, "source": s, "target": t})
            added_e.append(ce)
        return added_n, reused_n, added_e, skipped_e, errs


def expect(errors: list[str], cond: bool, msg: str):
    if not cond:
        errors.append(msg)


def main() -> int:
    with open(SEED, encoding="utf-8") as f:
        data = json.load(f)
    errors: list[str] = []
    warnings: list[str] = []

    g = MiniGraph()
    for n in data["nodes"]:
        g.upsert_node(n)
    nodes = g.nodes
    edges = data["edges"]

    # ── A. 图结构校验 ──
    seen_dep: set[tuple[str, str]] = set()
    seen_rel: set[frozenset] = set()
    edge_ids: set[str] = set()
    for e in edges:
        expect(errors, e["id"] not in edge_ids, f"dup edge id {e['id']}")
        edge_ids.add(e["id"])
        s, t = e["source"], e["target"]
        expect(errors, s != t, f"edge {e['id']}: self-loop")
        if s not in nodes or t not in nodes:
            errors.append(f"edge {e['id']}: dangling {s}->{t}")
            continue
        expect(errors, bool(e.get("explanation", "").strip()),
               f"edge {e['id']}: missing explanation")
        if e["type"] == "dependency":
            expect(errors, (s, t) not in seen_dep, f"dup dep {s}->{t}")
            seen_dep.add((s, t))
            expect(errors,
                   not (nodes[s]["type"] == "proposition" and nodes[t]["type"] == "definition"),
                   f"edge {e['id']}: prop→def dep forbidden")
        elif e["type"] == "related":
            key = frozenset((s, t))
            expect(errors, key not in seen_rel, f"dup/reversed related {s}-{t}")
            seen_rel.add(key)
        else:
            errors.append(f"edge {e['id']}: bad type")
        g.upsert_edge(e)

    # ── B. 命题完整性 ──
    for n in data["nodes"]:
        if n["type"] == "proposition":
            expect(errors, bool(n.get("assumptions")), f"prop {n['id']} no assumptions")
            expect(errors, bool(n.get("conclusions")), f"prop {n['id']} no conclusions")
            expect(errors, bool(n.get("formalContent", "").strip()),
                   f"prop {n['id']} no formalContent")
        elif not n.get("formalContent", "").strip():
            warnings.append(f"def {n['id']} no formalContent")

    # ── C. 别名规范键冲突 ──
    key_owner: dict[str, str] = {}
    for n in data["nodes"]:
        for name in [n["canonicalName"], n.get("displayName") or "", *n.get("aliases", [])]:
            if not name:
                continue
            k = normalize(name)
            if key_owner.get(k, n["id"]) != n["id"]:
                errors.append(f"alias key '{k}' collides: {key_owner[k]} vs {n['id']}")
            else:
                key_owner[k] = n["id"]

    # ── D. 验收遍历（§8.4） ──
    pre = {n["id"] for n in g.prereqs("gd06")}
    for nid in ("gd02", "gd03", "gd04", "gd05"):
        expect(errors, nid in pre, f"群 missing prerequisite {nid}")
    succ = {n["id"] for n in g.succs("gd06")}
    for nid in ("gd08", "gd07", "gd13"):
        expect(errors, nid in succ, f"群 missing successor {nid}")
    expect(errors, "gd10" in {n["id"] for n in g.succs("gd08")}, "子群→正规子群 missing")
    expect(errors, "gd11" in {n["id"] for n in g.succs("gd10")}, "正规子群→商群 missing")
    expect(errors, "gp03" in {n["id"] for n in g.related("gd09")}, "陪集—Lagrange related missing")
    expect(errors, "gp04" in {n["id"] for n in g.succs("gp03")}, "Lagrange→阶整除 missing")
    expect(errors, "gp05" in {n["id"] for n in g.succs("gp04")}, "阶整除→素数阶循环 missing")
    expect(errors, len(g.prereqs("gd06")) == 4, "群 should have exactly 4 prerequisites")
    expect(errors, {n["id"] for n in g.prereqs("gd11")} >= {"gd10", "gd09", "gd06"},
           "商群 multi-prerequisites missing")

    # ── E. 引擎行为镜像 ──
    # E1 别名解析
    expect(errors, (g.resolve("Group") or {}).get("id") == "gd06", "resolve('Group') failed")
    expect(errors, (g.resolve("群的定义") or {}).get("id") == "gd06", "resolve('群的定义') failed")
    expect(errors, (g.resolve("Lagrange's theorem") or {}).get("id") == "gp03",
           "resolve(alias) failed")

    # E2 不等价同名共存
    g2 = MiniGraph()
    g2.merge(nodes=[
        {"id": "rA", "type": "definition", "canonicalName": "环",
         "context": "含乘法单位元", "conventionTag": "standard"},
        {"id": "rB", "type": "definition", "canonicalName": "环",
         "context": "不要求乘法单位元", "conventionTag": "nonstandard"},
    ])
    expect(errors, len(g2.nodes) == 2, "non-equivalent same-name defs should coexist")

    # E3 幂等扩图
    def cands():
        return ({"id": "new1", "type": "definition", "canonicalName": "中心化子",
                 "aliases": ["centralizer"]},
                {"id": "gd06", "type": "definition", "canonicalName": "群"})

    def ecands():
        return ([{"id": "nx1", "source": "中心化子", "target": "群",
                  "type": "dependency", "explanation": "中心化子是群的子结构"}],
                [{"id": "nx2", "source": "群", "target": "子群",
                  "type": "dependency", "explanation": "已存在关系"}])

    n1, e1 = cands()
    ca, cb = ecands()
    _, _, ae1, sk1, _ = g.merge(nodes=[n1, n2 := {"id": "gd06", "type": "definition",
                                                "canonicalName": "群"}],
                              edges=[ca[0], cb[0]])
    cnt_n, cnt_e = len(g.nodes), len(g.edges)
    _, _, ae2, sk2, errs2 = g.merge(
        nodes=[{"id": "new1", "type": "definition", "canonicalName": "中心化子",
                "aliases": ["centralizer"]},
               {"id": "gd06", "type": "definition", "canonicalName": "群"}],
        edges=[{"id": "nx1", "source": "中心化子", "target": "群", "type": "dependency",
                "explanation": "中心化子是群的子结构"},
               {"id": "nx2", "source": "群", "target": "子群", "type": "dependency",
                "explanation": "已存在关系"}])
    expect(errors, len(ae1) == 1 and len(sk1) == 1,
           f"first merge: expected 1 added edge/1 skipped, got {len(ae1)}/{len(sk1)}")
    expect(errors, len(ae2) == 0 and len(sk2) == 2,
           f"repeat merge should be idempotent, got {len(ae2)}/{len(sk2)}")
    expect(errors, len(g.nodes) == cnt_n and len(g.edges) == cnt_e,
           "repeat expansion created duplicates")

    # E4 prop→def 禁止 / related 反向去重 / 自环
    _, _, _, _, errs3 = g.merge(edges=[{"id": "bad", "source": "gp03", "target": "gd09",
                                       "type": "dependency", "explanation": "x"}])
    expect(errors, any("prop→def" in e for e in errs3), "prop→def should be rejected")
    _, _, _, sk4, _ = g.merge(edges=[{"id": "rdup", "source": "gp03", "target": "gd09",
                                     "type": "related", "explanation": "repeat"}])
    expect(errors, len(sk4) == 1, "reversed related should be skipped")
    try:
        g.upsert_edge({"id": "sl", "source": "gd06", "target": "gd06",
                       "type": "dependency", "explanation": "x"})
        errors.append("self-loop not rejected")
    except ValueError:
        pass

    # ── 汇总 ──
    print(f"nodes={len(data['nodes'])} edges={len(edges)}")
    print(f"  definitions={sum(1 for n in data['nodes'] if n['type']=='definition')}"
          f" propositions={sum(1 for n in data['nodes'] if n['type']=='proposition')}")
    print(f"  dependency={sum(1 for e in edges if e['type']=='dependency')}"
          f" related={sum(1 for e in edges if e['type']=='related')}")
    for w in warnings:
        print("  WARN", w)
    if errors:
        print(f"ERRORS={len(errors)}")
        for e in errors:
            print("  FAIL", e)
        return 1
    print("ALL CHECKS PASSED ✓")
    return 0


if __name__ == "__main__":
    sys.exit(main())
