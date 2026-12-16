/// Procedural paper styles preserved when reading SGline open-note pages.
enum PaperKind {
  blank,
  dot,
  rule,
  grid,
  graph;

  static PaperKind fromName(String? name) {
    for (final p in PaperKind.values) {
      if (p.name == name) return p;
    }
    return PaperKind.dot;
  }
}

/// A4 at 72 dpi, in points.
const double a4Width = 595.0;
const double a4Height = 842.0;

class NotePage {
  const NotePage({
    required this.id,
    this.paper = PaperKind.dot,
    this.width = a4Width,
    this.height = a4Height,
    this.inkPath,
  });

  final String id;
  final PaperKind paper;
  final double width;
  final double height;
  final String? inkPath;
}
