using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ExCSS;

// SimUiLint — project-agnostic UXML/USS lint pass.
// Validates:
//   1. <Style src="..."> resolves to a real .uss file on disk.
//   2. class="..." tokens are declared in some loaded USS sheet (or in --known-class allowlist).
//   3. name="..." attributes are looked up by at least one C# file via Q/Query("name") or
//      a string-literal "name" reference (covers UQuery API + manual lookups).
//
// Exit 0 = clean (or only warnings), 1 = errors found (or --strict and any findings).

var argList = Environment.GetCommandLineArgs().Skip(1).ToList();
if (argList.Contains("--help") || argList.Contains("-h"))
{
    Console.WriteLine("""
        SimUiLint — UXML/USS lint pass for Unity UI Toolkit projects.

          --ui-root <path>      Directory to scan for *.uxml and *.uss. Repeatable. Default: cwd.
          --cs-root <path>      Directory to scan for C# controllers. Repeatable. Default: same as --ui-root.
          --known-class <name>  Allow a class name to be referenced without USS declaration. Repeatable.
                                Use for Unity built-ins or theme classes. Glob (`unity-*`) supported.
          --json <path>         Write a JSON report at <path>.
          --strict              Exit 1 if any warnings are found (default: errors only).
          --quiet               Suppress per-file findings on stdout (json/exit-code only).
        """);
    return 0;
}

var uiRoots = TakeAllValues(argList, "--ui-root").Select(Path.GetFullPath).ToList();
var csRoots = TakeAllValues(argList, "--cs-root").Select(Path.GetFullPath).ToList();
var known   = TakeAllValues(argList, "--known-class").ToList();
var jsonOut = TakeFirstValue(argList, "--json");
var strict  = argList.Remove("--strict");
var quiet   = argList.Remove("--quiet");
if (uiRoots.Count == 0) uiRoots.Add(Directory.GetCurrentDirectory());
if (csRoots.Count == 0) csRoots = uiRoots.ToList();

if (argList.Count > 0)
{
    Console.Error.WriteLine($"unrecognized arguments: {string.Join(' ', argList)}");
    return 2;
}

// Always allow these — every UI Toolkit project references them.
var defaultBuiltins = new[] {
    "unity-*",  // covers unity-base-field, unity-button, unity-label, unity-text-element, ...
};
known.AddRange(defaultBuiltins);
var knownGlobs = known.Select(GlobToRegex).ToList();

// File discovery.
var uxmlFiles = uiRoots.SelectMany(r => SafeEnumerate(r, "*.uxml")).Distinct().OrderBy(p => p).ToList();
var ussFiles  = uiRoots.SelectMany(r => SafeEnumerate(r, "*.uss"))  .Distinct().OrderBy(p => p).ToList();
var csFiles   = csRoots.SelectMany(r => SafeEnumerate(r, "*.cs"))   .Distinct().ToList();

if (!quiet) Console.WriteLine($"corpus: {uxmlFiles.Count} uxml, {ussFiles.Count} uss, {csFiles.Count} controller .cs");

// Parse all USS upfront → set of declared class names.
var declaredClasses = new HashSet<string>();
var ussErrors = new List<string>();
var ussParser = new StylesheetParser();
foreach (var uss in ussFiles)
{
    try
    {
        var sheet = ussParser.Parse(File.ReadAllText(uss));
        var rules = sheet.StyleRules.OfType<StyleRule>();
        foreach (var rule in rules)
        foreach (Match m in Regex.Matches(rule.SelectorText, @"\.([A-Za-z0-9_-]+)"))
            declaredClasses.Add(m.Groups[1].Value);
    }
    catch (Exception ex) { ussErrors.Add($"{uss}: {ex.Message}"); }
}

// Build C# Q/Query lookup set — accepts: Q("name"), Query("name"), q<T>("name"),
// Query<T>("name"), Q<T>("name", className: "..."), and bare string-literal "name" matches.
var lookedUpNames = new HashSet<string>();
var qRegex = new Regex(@"\b[Qq](?:uery)?\s*(?:<[^>]+>)?\s*\(\s*""([^""]+)""", RegexOptions.Compiled);
var stringLitRegex = new Regex(@"""([A-Za-z_][A-Za-z0-9_-]*)""", RegexOptions.Compiled);
foreach (var cs in csFiles)
{
    var src = File.ReadAllText(cs);
    foreach (Match m in qRegex.Matches(src)) lookedUpNames.Add(m.Groups[1].Value);
    // Permissive fallback: any kebab-case string literal is treated as a possible name lookup.
    // This drops false-positives at the cost of catching fewer real bugs — acceptable for spike-tier.
    foreach (Match m in stringLitRegex.Matches(src))
    {
        var s = m.Groups[1].Value;
        if (s.Contains('-')) lookedUpNames.Add(s);
    }
}

var unityNs = (XNamespace)"UnityEngine.UIElements";
var findings = new List<Finding>();

foreach (var uxml in uxmlFiles)
{
    XDocument doc;
    try { doc = XDocument.Load(uxml); }
    catch (Exception ex) { findings.Add(new Finding(uxml, "PARSE", "error", ex.Message)); continue; }

    var here = Path.GetDirectoryName(uxml)!;
    foreach (var styleEl in doc.Descendants().Where(e => e.Name.LocalName == "Style"))
    {
        var src = (string?)styleEl.Attribute("src");
        if (string.IsNullOrWhiteSpace(src)) continue;
        var resolved = ResolveStyleSrc(src!, here, uiRoots);
        if (resolved == null || !File.Exists(resolved))
            findings.Add(new Finding(uxml, "STYLE_SRC_MISSING", "error",
                $"<Style src=\"{src}\"> does not resolve to an existing .uss file"));
    }

    var elements = doc.Descendants().Where(e => e.Name.Namespace == unityNs).ToList();
    foreach (var e in elements)
    {
        var classAttr = (string?)e.Attribute("class");
        if (!string.IsNullOrWhiteSpace(classAttr))
        {
            foreach (var cls in classAttr!.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (declaredClasses.Contains(cls)) continue;
                if (knownGlobs.Any(g => g.IsMatch(cls))) continue;
                findings.Add(new Finding(uxml, "CLASS_UNDECLARED", "warning",
                    $"<{e.Name.LocalName} class=\"{cls}\"> — '{cls}' not declared in any loaded USS sheet"));
            }
        }

        var nameAttr = (string?)e.Attribute("name");
        if (!string.IsNullOrWhiteSpace(nameAttr) && !lookedUpNames.Contains(nameAttr!))
        {
            findings.Add(new Finding(uxml, "NAME_UNREFERENCED", "warning",
                $"<{e.Name.LocalName} name=\"{nameAttr}\"> — no C# controller looks up this name"));
        }
    }
}

// Report.
if (!quiet)
{
    foreach (var ue in ussErrors) Console.WriteLine($"USS PARSE ERROR  {ue}");
    foreach (var g in findings.GroupBy(f => f.File).OrderBy(g => g.Key))
    {
        Console.WriteLine();
        Console.WriteLine($"── {Display(g.Key)} ──");
        foreach (var f in g.OrderBy(x => x.Severity).ThenBy(x => x.Code))
            Console.WriteLine($"  [{f.Severity.ToUpper()}] {f.Code}: {f.Message}");
    }
}

var errCount  = findings.Count(f => f.Severity == "error") + ussErrors.Count;
var warnCount = findings.Count(f => f.Severity == "warning");
if (!quiet)
{
    Console.WriteLine();
    Console.WriteLine($"summary: {errCount} error(s), {warnCount} warning(s)");
}

if (jsonOut != null)
{
    File.WriteAllText(jsonOut, JsonSerializer.Serialize(new
    {
        corpus = new { uxml = uxmlFiles.Count, uss = ussFiles.Count, cs = csFiles.Count },
        ussErrors,
        findings = findings.Select(f => new { f.File, f.Code, f.Severity, f.Message }),
    }, new JsonSerializerOptions { WriteIndented = true }));
    if (!quiet) Console.WriteLine($"json:    {jsonOut}");
}

return errCount > 0 || (strict && warnCount > 0) ? 1 : 0;

// helpers below
static IEnumerable<string> SafeEnumerate(string root, string pattern) =>
    Directory.Exists(root) ? Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories) : Array.Empty<string>();

static string? ResolveStyleSrc(string src, string here, List<string> uiRoots)
{
    if (src.StartsWith("project://"))
    {
        // project://database/Assets/Foo/Bar.uss?fileID=...
        var path = src.Substring("project://database/".Length).Split('?')[0];
        return uiRoots.Select(root => Path.Combine(root, path)).FirstOrDefault(File.Exists)
            ?? Path.Combine(here, path);
    }
    if (src.StartsWith("/")) return Path.Combine(here, src.TrimStart('/'));
    return Path.GetFullPath(Path.Combine(here, src));
}

static List<string> TakeAllValues(List<string> args, string flag)
{
    var values = new List<string>();
    while (true)
    {
        var ix = args.IndexOf(flag);
        if (ix < 0 || ix + 1 >= args.Count) break;
        values.Add(args[ix + 1]);
        args.RemoveAt(ix + 1);
        args.RemoveAt(ix);
    }
    return values;
}

static string? TakeFirstValue(List<string> args, string flag)
{
    var ix = args.IndexOf(flag);
    if (ix < 0 || ix + 1 >= args.Count) return null;
    var v = args[ix + 1];
    args.RemoveAt(ix + 1);
    args.RemoveAt(ix);
    return v;
}

static Regex GlobToRegex(string g) =>
    new("^" + Regex.Escape(g).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.Compiled);

static string Display(string p) {
    var cwd = Directory.GetCurrentDirectory();
    return p.StartsWith(cwd) ? Path.GetRelativePath(cwd, p) : p;
}

record Finding(string File, string Code, string Severity, string Message);
