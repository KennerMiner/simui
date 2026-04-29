using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ExCSS;
using YogaNode = Facebook.Yoga.Node;
using YogaConfig = Facebook.Yoga.Config;
using YogaFlex = Facebook.Yoga.FlexDirection;
using YogaDir = Facebook.Yoga.Direction;
using YogaDim = Facebook.Yoga.Dimension;
using YogaEdge = Facebook.Yoga.PhysicalEdge;
using YogaSize = Facebook.Yoga.StyleSizeLength;
using YogaLen = Facebook.Yoga.StyleLength;
using YogaAlign = Facebook.Yoga.Align;
using YogaJustify = Facebook.Yoga.Justify;
using YogaPosition = Facebook.Yoga.PositionType;
using YogaDisplay = Facebook.Yoga.Display;
using FloatOptional = Facebook.Yoga.FloatOptional;
using LayoutAlgorithm = Facebook.Yoga.LayoutAlgorithm;

// SimUiSnapshot — produce a stable JSON box-tree for a Unity UI Toolkit screen.
// Project-agnostic CLI:
//   --uxml <path>             UXML file to load. Repeatable for batched rendering.
//   --resolve-style-from <d>  Directory used to resolve <Style src="..."> refs. Repeatable.
//                             Defaults to the UXML's own directory.
//   --viewport WxH            Viewport size (px). Repeatable. Default: 1280x720.
//   --output <dir>            Where to write the {uxml-stem}.{viewport}.json files.
//                             Default: cwd/snapshots/.

var argList = Environment.GetCommandLineArgs().Skip(1).ToList();
if (argList.Contains("--help") || argList.Contains("-h"))
{
    Console.WriteLine("""
        SimUiSnapshot — UXML/USS layout snapshot to JSON.

          --uxml <path>             UXML file to render. Repeatable.
          --resolve-style-from <d>  Directory to resolve <Style src> from. Repeatable.
          --viewport <WxH>          Viewport size. Repeatable. Default 1280x720.
          --output <dir>            Output directory. Default ./snapshots.
        """);
    return 0;
}

var uxmlPaths = TakeAll(argList, "--uxml").Select(Path.GetFullPath).ToList();
var styleRoots = TakeAll(argList, "--resolve-style-from").Select(Path.GetFullPath).ToList();
var viewports = TakeAll(argList, "--viewport").Select(ParseViewport).ToList();
var output = TakeFirst(argList, "--output") ?? Path.Combine(Directory.GetCurrentDirectory(), "snapshots");

if (uxmlPaths.Count == 0) { Console.Error.WriteLine("--uxml required"); return 2; }
if (viewports.Count == 0) viewports.Add((1280, 720));
if (argList.Count > 0) { Console.Error.WriteLine($"unrecognized: {string.Join(' ', argList)}"); return 2; }

Directory.CreateDirectory(output);

var unityNs = (XNamespace)"UnityEngine.UIElements";
foreach (var uxml in uxmlPaths)
{
    XDocument doc;
    try { doc = XDocument.Load(uxml); }
    catch (Exception ex) { Console.Error.WriteLine($"parse {uxml}: {ex.Message}"); continue; }

    // Collect <Style src=...> referenced sheets.
    var rules = new List<UssRule>();
    var here = Path.GetDirectoryName(uxml)!;
    var styleSearch = new[] { here }.Concat(styleRoots).Distinct().ToList();
    foreach (var styleEl in doc.Descendants().Where(e => e.Name.LocalName == "Style"))
    {
        var src = (string?)styleEl.Attribute("src");
        if (string.IsNullOrWhiteSpace(src)) continue;
        var resolved = styleSearch.Select(d => Path.Combine(d, src!)).FirstOrDefault(File.Exists);
        if (resolved != null) rules.AddRange(LoadUss(resolved));
    }

    var rootEl = doc.Descendants().FirstOrDefault(e => e.Name.Namespace == unityNs && e.Name.LocalName != "UXML" && e.Name.LocalName != "Style");
    if (rootEl == null) { Console.Error.WriteLine($"no UI root in {uxml}"); continue; }

    foreach (var (vw, vh) in viewports)
    {
        var box = BuildVisualTree(rootEl, rules);
        ApplyViewportRoot(box, vw, vh);
        LayoutAlgorithm.CalculateLayout(box.Yoga, vw, vh, YogaDir.LTR);

        var stem = Path.GetFileNameWithoutExtension(uxml);
        var outPath = Path.Combine(output, $"{stem}.{vw}x{vh}.json");
        var snapshot = new {
            uxml = Path.GetFileName(uxml),
            viewport = new { w = vw, h = vh },
            tree = SerializeBox(box, includeStyles: true),
        };
        File.WriteAllText(outPath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"  {Path.GetRelativePath(Directory.GetCurrentDirectory(), outPath)}  ({CountNodes(box)} nodes)");
    }
}

return 0;

// ─── helpers ─────────────────────────────────────────────────────────

static List<string> TakeAll(List<string> args, string flag)
{
    var values = new List<string>();
    while (true)
    {
        var ix = args.IndexOf(flag);
        if (ix < 0 || ix + 1 >= args.Count) break;
        values.Add(args[ix + 1]); args.RemoveAt(ix + 1); args.RemoveAt(ix);
    }
    return values;
}
static string? TakeFirst(List<string> args, string flag) {
    var ix = args.IndexOf(flag);
    if (ix < 0 || ix + 1 >= args.Count) return null;
    var v = args[ix + 1]; args.RemoveAt(ix + 1); args.RemoveAt(ix); return v;
}
static (int w, int h) ParseViewport(string s) {
    var p = s.Split('x'); return (int.Parse(p[0]), int.Parse(p[1]));
}

static List<UssRule> LoadUss(string path)
{
    var parser = new StylesheetParser();
    var sheet = parser.Parse(File.ReadAllText(path));
    var rules = new List<UssRule>();
    foreach (var rule in sheet.StyleRules.OfType<StyleRule>())
    {
        // Decompose the rule's declarations once via ExCSS's typed Declarations enumerable.
        var decls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in rule.Style.Declarations)
            decls[prop.Name.ToLowerInvariant()] = prop.Value;
        // For each comma-separated selector, take simple `.foo` ones.
        foreach (var sel in rule.SelectorText.Split(','))
        {
            var s = sel.Trim();
            // Skip pseudo-classes and complex selectors entirely. Spike-tier scope.
            if (s.Contains(':') || s.Contains(' ') || s.Contains('>') || s.Contains('+')) continue;
            if (!s.StartsWith(".")) continue;
            var cls = s[1..];
            if (Regex.IsMatch(cls, @"^[A-Za-z0-9_-]+$"))
                rules.Add(new UssRule(cls, decls));
        }
    }
    return rules;
}

static Box BuildVisualTree(XElement el, List<UssRule> rules)
{
    var box = new Box { Tag = el.Name.LocalName };
    box.Name = (string?)el.Attribute("name");
    var classAttr = (string?)el.Attribute("class");
    if (!string.IsNullOrWhiteSpace(classAttr))
        box.Classes = classAttr.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
    var inline = (string?)el.Attribute("style");
    if (!string.IsNullOrWhiteSpace(inline))
    {
        foreach (var d in inline.Split(';'))
        {
            var m = Regex.Match(d, @"^\s*([a-zA-Z\-]+)\s*:\s*(.+?)\s*$");
            if (m.Success) box.InlineStyle[m.Groups[1].Value.ToLowerInvariant()] = m.Groups[2].Value;
        }
    }

    // Resolve cascade: for each class in declaration order, merge any matching rule's decls.
    foreach (var cls in box.Classes)
        foreach (var rule in rules.Where(r => r.ClassName == cls))
            foreach (var (k, v) in rule.Declarations)
                box.Resolved[k] = v;
    foreach (var (k, v) in box.InlineStyle) box.Resolved[k] = v;

    ApplyResolvedStyle(box);

    var unityNs = (XNamespace)"UnityEngine.UIElements";
    foreach (var child in el.Elements().Where(c => c.Name.Namespace == unityNs && c.Name.LocalName != "Style"))
    {
        var cb = BuildVisualTree(child, rules);
        box.Yoga.InsertChild(cb.Yoga, (UIntPtr)box.Children.Count);
        box.Children.Add(cb);
    }
    return box;
}

static void ApplyResolvedStyle(Box box)
{
    var s = box.Yoga.Style;
    var d = box.Resolved;

    // Skip layout entirely for display:none subtrees.
    if (d.TryGetValue("display", out var disp) && disp.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
        s.Display = YogaDisplay.None;

    // Dimensions.
    if (TryPx(d, "width", out var w))    s.SetDimension(YogaDim.Width,  YogaSize.Points(w));
    if (TryPx(d, "height", out var h))   s.SetDimension(YogaDim.Height, YogaSize.Points(h));
    if (TryPx(d, "min-width", out var mw)) s.SetMinDimension(YogaDim.Width, YogaSize.Points(mw));
    if (TryPx(d, "max-width", out var Mw)) s.SetMaxDimension(YogaDim.Width, YogaSize.Points(Mw));
    if (TryPx(d, "min-height", out var mh)) s.SetMinDimension(YogaDim.Height, YogaSize.Points(mh));
    if (TryPx(d, "max-height", out var Mh)) s.SetMaxDimension(YogaDim.Height, YogaSize.Points(Mh));

    // Flex props.
    if (d.TryGetValue("flex-direction", out var fd))
        s.FlexDirection = fd.Trim() == "row" ? YogaFlex.Row :
                          fd.Trim() == "row-reverse" ? YogaFlex.RowReverse :
                          fd.Trim() == "column-reverse" ? YogaFlex.ColumnReverse : YogaFlex.Column;
    if (TryFloat(d, "flex-grow",   out var fg)) s.FlexGrow   = new FloatOptional(fg);
    if (TryFloat(d, "flex-shrink", out var fs)) s.FlexShrink = new FloatOptional(fs);

    if (d.TryGetValue("justify-content", out var jc))
        s.JustifyContent = jc.Trim() switch {
            "flex-start" => YogaJustify.FlexStart, "flex-end" => YogaJustify.FlexEnd,
            "center" => YogaJustify.Center, "space-between" => YogaJustify.SpaceBetween,
            "space-around" => YogaJustify.SpaceAround, "space-evenly" => YogaJustify.SpaceEvenly,
            _ => YogaJustify.FlexStart };
    if (d.TryGetValue("align-items", out var ai))
        s.AlignItems = ParseAlign(ai);
    if (d.TryGetValue("align-self", out var asv))
        s.AlignSelf = ParseAlign(asv);

    // Padding (px only; supports 4/2/1-value shorthand).
    if (d.TryGetValue("padding", out var pad))     ApplyEdgeShorthand(pad, (e, p) => s.SetPadding(e, YogaLen.Points(p)));
    if (TryPx(d, "padding-top",    out var pt)) s.SetPadding(EdgeOf("top"),    YogaLen.Points(pt));
    if (TryPx(d, "padding-bottom", out var pb)) s.SetPadding(EdgeOf("bottom"), YogaLen.Points(pb));
    if (TryPx(d, "padding-left",   out var pl)) s.SetPadding(EdgeOf("left"),   YogaLen.Points(pl));
    if (TryPx(d, "padding-right",  out var pr)) s.SetPadding(EdgeOf("right"),  YogaLen.Points(pr));

    // Margin.
    if (d.TryGetValue("margin", out var mar))      ApplyEdgeShorthand(mar, (e, p) => s.SetMargin(e, YogaLen.Points(p)));
    if (TryPx(d, "margin-top",    out var mt)) s.SetMargin(EdgeOf("top"),    YogaLen.Points(mt));
    if (TryPx(d, "margin-bottom", out var mb)) s.SetMargin(EdgeOf("bottom"), YogaLen.Points(mb));
    if (TryPx(d, "margin-left",   out var ml)) s.SetMargin(EdgeOf("left"),   YogaLen.Points(ml));
    if (TryPx(d, "margin-right",  out var mr)) s.SetMargin(EdgeOf("right"),  YogaLen.Points(mr));

    // Position.
    if (d.TryGetValue("position", out var pos) && pos.Trim() == "absolute")
        s.PositionType = YogaPosition.Absolute;
    if (TryPx(d, "left",   out var L)) s.SetPosition(EdgeOf("left"),   YogaLen.Points(L));
    if (TryPx(d, "right",  out var R)) s.SetPosition(EdgeOf("right"),  YogaLen.Points(R));
    if (TryPx(d, "top",    out var T)) s.SetPosition(EdgeOf("top"),    YogaLen.Points(T));
    if (TryPx(d, "bottom", out var B)) s.SetPosition(EdgeOf("bottom"), YogaLen.Points(B));

    static YogaAlign ParseAlign(string v) => v.Trim() switch {
        "flex-start" => YogaAlign.FlexStart, "flex-end" => YogaAlign.FlexEnd,
        "center" => YogaAlign.Center, "stretch" => YogaAlign.Stretch,
        "baseline" => YogaAlign.Baseline, "auto" => YogaAlign.Auto,
        _ => YogaAlign.Auto };
}

static Facebook.Yoga.Edge EdgeOf(string s) => s switch {
    "top" => Facebook.Yoga.Edge.Top, "bottom" => Facebook.Yoga.Edge.Bottom,
    "left" => Facebook.Yoga.Edge.Left, "right" => Facebook.Yoga.Edge.Right, _ => Facebook.Yoga.Edge.All };

static void ApplyEdgeShorthand(string raw, Action<Facebook.Yoga.Edge, float> apply)
{
    var parts = Regex.Replace(raw, @"\s+", " ").Trim().Split(' ');
    var px = parts.Select(p => float.TryParse(p.TrimEnd('p','x','%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 0f).ToArray();
    if (px.Length == 1) { apply(Facebook.Yoga.Edge.All, px[0]); return; }
    if (px.Length == 2) { apply(EdgeOf("top"), px[0]); apply(EdgeOf("bottom"), px[0]); apply(EdgeOf("left"), px[1]); apply(EdgeOf("right"), px[1]); return; }
    if (px.Length == 4) {
        apply(EdgeOf("top"),    px[0]); apply(EdgeOf("right"), px[1]);
        apply(EdgeOf("bottom"), px[2]); apply(EdgeOf("left"),  px[3]); return;
    }
}

static bool TryPx(Dictionary<string, string> d, string key, out float v)
{
    v = 0f;
    if (!d.TryGetValue(key, out var raw)) return false;
    return float.TryParse(raw.Trim().TrimEnd('p','x','%'), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
}
static bool TryFloat(Dictionary<string, string> d, string key, out float v)
{
    v = 0f;
    if (!d.TryGetValue(key, out var raw)) return false;
    return float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
}

static void ApplyViewportRoot(Box box, int w, int h)
{
    box.Yoga.Style.SetDimension(YogaDim.Width,  YogaSize.Points(w));
    box.Yoga.Style.SetDimension(YogaDim.Height, YogaSize.Points(h));
}

static object SerializeBox(Box box, bool includeStyles)
{
    var lr = box.Yoga.GetLayout();
    return new {
        tag = box.Tag,
        name = box.Name,
        classes = box.Classes.Count == 0 ? null : box.Classes,
        layout = new {
            x = Round(lr.Position(YogaEdge.Left)),
            y = Round(lr.Position(YogaEdge.Top)),
            w = Round(lr.Dimension(YogaDim.Width)),
            h = Round(lr.Dimension(YogaDim.Height)),
        },
        styles = includeStyles && box.Resolved.Count > 0
            ? box.Resolved.OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key, kv => kv.Value)
            : null,
        children = box.Children.Count == 0 ? null : box.Children.Select(c => SerializeBox(c, includeStyles)).ToList(),
    };
}

// NaN sentinel preserved as -1 in the JSON so diff-based regression detection still works
// without confusing genuine zero with "Yoga didn't compute it". See Spike 003 README.
static double Round(float v) => float.IsNaN(v) || float.IsInfinity(v) ? -1 : Math.Round(v, 2);

static int CountNodes(Box b) => 1 + b.Children.Sum(CountNodes);

// ─── types ───────────────────────────────────────────────────────────

record UssRule(string ClassName, Dictionary<string, string> Declarations);

class Box {
    public string Tag = "";
    public string? Name;
    public List<string> Classes = new();
    public Dictionary<string, string> InlineStyle = new();
    public Dictionary<string, string> Resolved = new();
    public List<Box> Children = new();
    public YogaNode Yoga = new YogaNode();
}
