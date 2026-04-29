# SimUI

Headless tooling for Unity UI Toolkit projects. Lints UXML/USS and produces structural layout
snapshots **outside the Unity editor** — fast enough to run in pre-push gates and CI alongside
your other build checks.

Two console tools:

| Tool | Purpose | Status |
|------|---------|--------|
| **SimUiLint** | Lints `<Style src>` resolution, undeclared classes, dangling `name=` controller hooks | ✓ Production-ready |
| **SimUiSnapshot** | Produces JSON box-tree per (UXML × viewport) for diff-based regression detection | ⚠ Structural ready; geometry partial — see [Yoga.Net constraint](#known-constraints) |

Built on a NuGet-first stack — no `UnityCsReference` vendoring, no Unity install required.

## Why this exists

Unity UI Toolkit content is XML (`*.uxml`) plus CSS-subset stylesheets (`*.uss`) plus C#
controllers that hook into the tree via `Q<T>("name")`. Three failure modes get past the
compiler and surface only at runtime:

1. A `<Style src="StylesA.uss"/>` that gets renamed but the UXML reference doesn't update.
2. A `class="my-thing"` whose USS rule was deleted or typo'd.
3. A `name="btn-foo"` whose controller hook was renamed to `"btn-bar"` but only one side updated.

These are catchable with a static lint. SimUI runs the lint in <1s on a typical UI corpus.

## Install

Requires .NET 9 SDK. Clone and run:

```bash
git clone git@github.com:KennerMiner/simui.git
cd simui

# Lint a project
dotnet run -c Release --project SimUiLint -- \
  --ui-root /path/to/Assets/Resources/UI \
  --cs-root /path/to/Assets \
  --strict

# Snapshot a screen at three viewports
dotnet run -c Release --project SimUiSnapshot -- \
  --uxml /path/to/MyScreen.uxml \
  --resolve-style-from /path/to/styles \
  --viewport 1280x720 --viewport 1920x1080 \
  --output ./snapshots
```

## SimUiLint

Three checks per UXML file:

| Code | Severity | Meaning |
|------|----------|---------|
| `STYLE_SRC_MISSING` | error (exit 1) | `<Style src="X"/>` doesn't resolve to an existing file. |
| `CLASS_UNDECLARED` | warning | `class="X"` with no matching USS rule and not in `--known-class` allowlist. |
| `NAME_UNREFERENCED` | warning | `name="X"` without a matching `Q/Query("X")` lookup or kebab-case string literal in the C# corpus. |

```
SimUiLint flags
  --ui-root <path>      Repeatable. Scan for *.uxml and *.uss.
  --cs-root <path>      Repeatable. Scan for *.cs controllers.
                        IMPORTANT: defaults to --ui-root if omitted.
                        Most projects don't co-locate UI and controllers — pass it explicitly.
  --known-class <name>  Repeatable. Glob-aware allowlist (default includes `unity-*`).
  --json <path>         Write machine-readable JSON report.
  --strict              Exit 1 if any warnings found (default: errors only).
  --quiet               Suppress per-file output (json/exit-code only).
```

### Pre-push gate example

```bash
#!/bin/bash
# scripts/ui-lint-smoke.sh
set -euo pipefail
dotnet run -c Release --project SimUiLint -- \
  --ui-root Assets/Resources/UI \
  --cs-root Assets \
  --json /tmp/ui-lint.json \
  --quiet
```

## SimUiSnapshot

Loads a UXML, resolves USS class cascade, runs Yoga layout, dumps JSON:

```json
{
  "uxml": "MyScreen.uxml",
  "viewport": { "w": 1280, "h": 720 },
  "tree": {
    "tag": "VisualElement",
    "name": "screen-root",
    "classes": ["screen", "screen--main-menu"],
    "layout": { "x": 0, "y": 0, "w": 1280, "h": 720 },
    "styles": { "flex-direction": "column", "padding": "40px", ... },
    "children": [ ... ]
  }
}
```

```
SimUiSnapshot flags
  --uxml <path>             Repeatable. UXML file to render.
  --resolve-style-from <d>  Repeatable. Directories to resolve <Style src> from.
                            Defaults to the UXML's own directory.
  --viewport <WxH>          Repeatable. Default 1280x720.
  --output <dir>            Default ./snapshots.
```

Use case: commit baseline JSON snapshots, regenerate in CI, `diff -r` against baseline. Any
UXML/USS change that affects shape, class-list, or cascade resolution shows up as a JSON diff.
Geometry diffs depend on the Yoga.Net fix below.

## Known Constraints

- **Yoga.Net 3.2.3 parent-child geometry bug.** When a parent node has explicit dimensions, ALL
  children return NaN for layout dimensions, regardless of their own explicit dimensions. The
  snapshot serializes NaN as `-1` so your diffs stay honest. Standalone (no children) layouts
  work correctly. The structural snapshot still ships value for shape/cascade regression
  detection — geometry diffs wait on either an upstream fix or a focused vendor of
  `UnityCsReference/Modules/UIElements/Core/Layout/`.

- **Selector engine is single-class only.** `.foo` selectors match; `.foo > .bar`, `:hover`,
  `:focus`, and other compound selectors are intentionally skipped. Pseudo-state styles rarely
  affect layout, but if your project uses `:focus { width: ... }` (uncommon) you'll need to
  expand the matcher.

- **22 USS properties mapped to Yoga.** `width`, `height`, `min/max-*`, `flex-direction`,
  `flex-grow/shrink`, `justify-content`, `align-items/self`, `padding(-trbl)`, `margin(-trbl)`,
  `position`, `left/right/top/bottom`, `display: none`. Anything else (color, font, transitions,
  transforms, background) is silently ignored — they don't affect layout.

## How it works (architecture)

```
UXML files ──► System.Xml.Linq ──► tree of <VisualElement>
USS files  ──► ExCSS 4.3.1     ──► IEnumerable<StyleRule>
                                          │
                                          ▼
                              cascade resolution
                              (class declaration order
                               → inline style="..." last)
                                          │
                                          ▼
                       map 22 USS props → Facebook.Yoga.Style
                                          │
                                          ▼
                         LayoutAlgorithm.CalculateLayout
                                          │
                                          ▼
                                JSON box-tree output
```

No `UnityEngine`, no `UnityEditor`, no Unity install. Three NuGet packages
(`ExCSS`, `Yoga.Net`, plus `System.Xml.Linq` from BCL) and ~500 lines of C# total.

## Why not vendor UnityCsReference?

Tempting — Unity publishes the runtime UI Toolkit source as managed C#. But:

1. **UXML parser isn't in `Modules/UIElements`** — it's in `Modules/UIElementsEditor/UIElementsViewImporter.cs`,
   which depends on `UnityEditor.AssetImporters` (the asset-import pipeline). Vendoring requires
   stubbing or replacing that surface.
2. **USS parser wraps `ExCSS`** — Unity's `StyleSheetImporterImpl.cs` uses the same NuGet
   library you can take a `PackageReference` to. There's nothing proprietary to vendor.
3. **Yoga is native** — `Modules/UIElements/Core/Layout/Native/LayoutNative.bindings.cs` is a
   binding, not an implementation. You'd still need a managed Yoga binding (e.g. `Yoga.Net`).

So the wholesale-lift trade is: take a multi-module fork tracking Unity revisions, in exchange
for ~95% of UI Toolkit surface (data binding, scheduler, focus ring, transitions, animation,
IMGUI, accessibility, drag-and-drop) you don't need for headless lint+snapshot.

## License

MIT. See [LICENSE](LICENSE).

## Acknowledgements

- [ExCSS](https://github.com/TylerBrinks/ExCSS) — the same .NET CSS parser Unity itself uses.
- [Yoga.Net](https://www.nuget.org/packages/Yoga.Net) — managed AOT-friendly port of
  Facebook.Yoga.
- Unity Technologies for [UnityCsReference](https://github.com/Unity-Technologies/UnityCsReference) —
  invaluable when figuring out how UI Toolkit actually parses things.
