# Spike U1: HTML/CSS engine building blocks

**Question** ([UI-Plan.md](../../../UI-Plan.md) §3.2, §3.3): which layers of the U1 engine can come from packages, and how do they run on os.net against stock .NET and against code of our own written to the plan's rules (§4.2: sealed classes, arrays, dense ints)?

**Result (2026-11-28):**

- **Write our own document, CSS and style layers.**
  - In the guest, AngleSharp.Css styles the test page in 52.7 ms through its best API, and allocates 7.6 MiB doing it. Through its standard API (`GetComputedStyle`) it takes 1.05 s and allocates 261 MiB.
  - The prototype here takes 1.08 ms and allocates 0.4 MiB. It is within 1.1–1.3 times stock .NET's speed, where AngleSharp runs at 2.6 times.
- **SixLabors.Fonts 3.x shapes fast enough, but is excluded by its licence.**
  - Its licence is conditional, and its Release builds need a licence key, which OS-Plan §5.4 rules out.
  - The text layer is our own instead (UI-Engine-Plan.md §4.6).
  - Its measurements stay below as a yardstick, and its first-call cost of 1.8 s in the guest is still worth understanding as an os.net finding.

## Method

- **Corpus** (`HtmlSpike/Corpus.cs`): a page shaped like an OS UI, generated with a fixed seed:
  - panels, cards, rows, labels, values, text and buttons;
  - 2,852 elements and 341 rules (class, compound, descendant, child, id and `:first-child` selectors, custom properties);
  - 133 KiB of HTML and 20 KiB of CSS.
- **The restyle workload** toggles a class on a panel and restyles its subtree of 178 elements. Rules such as `.active .card` depend on that class.
- **The prototype** (`HtmlSpike/Mini.cs`):
  - a strict tokenizer and a sealed DOM;
  - atoms as dense ints;
  - typed declarations;
  - rules bucketed by the rightmost compound's id, class or tag, held in arrays indexed by atom;
  - right-to-left matching and the cascade into a typed style, with sibling style sharing;
  - optionally, an ancestor filter: counts of the ancestors' atoms, so a selector is rejected before it is matched. This is Blink's and WebKit's Bloom filter; it is exact here because atoms are dense.
- **Text** (`FontSpike`, removed once the package was excluded): SixLabors.Fonts 3.2.1 with Liberation Sans (OFL), on 100 paragraphs of 100 characters:
  - shaping through `TextShaper.Shape` into a `TextShapingBuffer`, with no layout;
  - the package's own wrapping layout (`TextMeasurer.CountLines`, 300 px);
  - outlines of 94 ASCII glyphs through `IGlyphRenderer`.
- **Machines:**
  - Ryzen 7 9700X host.
  - Stock .NET 11.0.0 natively, measured twice:
    - with `DOTNET_TieredCompilation=0`, which gives optimised code from the start, as os.net's JIT does; this is the steady-state reference;
    - with the default tiering. Nine iterations stay mostly at tier 0, so this column shows what short runs cost.
  - os.net under KVM with 4 CPUs and 512 MiB, run from the shell (`run-guest.sh`). The third and later runs on one disk, so P8's code cache is warm.
- **Measures:** each workload's first run is "cold"; it includes JIT compilation. Warm figures are the median of the remaining 8 runs. Allocations are counted per run.

## Results: warm medians

| Workload | Stock, optimised | Stock, tiering | os.net | os.net ÷ stock, optimised | Allocated per run |
|---|---:|---:|---:|---:|---:|
| AngleSharp: parse the HTML | 2.11 ms | 6.80 | 3.22 | 1.5 | 1.5 MiB |
| AngleSharp: parse the CSS | 1.21 | 3.56 | 1.90 | 1.6 | 1.2 MiB |
| AngleSharp.Css: every computed style (`GetComputedStyle`) | 404 | 305 | 1,052 | 2.6 | 261 MiB |
| AngleSharp.Css: restyle 178 elements (`GetComputedStyle`) | 24.9 | 17.5 | 66.1 | 2.7 | 16.4 MiB |
| AngleSharp.Css: every computed style, reusing the parent's (`ComputeDeclarationsWithParent`) | 20.6 | 12.0 | 52.7 | 2.6 | 7.6 MiB |
| AngleSharp.Css: restyle 178 elements, reusing the parent's | 1.30 | 0.78 | 3.43 | 2.6 | 0.5 MiB |
| Prototype: parse the HTML | 0.234 | 0.64 | 0.688 | 2.9 | 0.56 MiB |
| Prototype: parse the CSS, build the index | 0.195 | 0.41 | 0.338 | 1.7 | 0.39 MiB |
| Prototype: every style | 2.36 | 12.0 | 2.61 | 1.1 | 0.40 MiB |
| Prototype: restyle 178 elements | 0.146 | 0.73 | 0.160 | 1.1 | 26 KiB |
| **Prototype with the ancestor filter: every style** | 0.977 | 4.66 | **1.081** | 1.1 | 0.40 MiB |
| **Prototype with the ancestor filter: restyle 178 elements** | 0.054 | 0.28 | **0.067** | 1.2 | 26 KiB |
| Fonts: shape 10,000 characters | 0.823 | 7.36 | 1.761 | 2.1 | 2 KiB |
| Fonts: the package's wrapping layout, 10,000 characters | 3.11 | 26.1 | 5.13 | 1.7 | 5.8 MiB |
| Fonts: outlines of 94 glyphs | 0.056 | 0.51 | 0.191 | 3.4 | 51 KiB |

## Results: first runs in the guest

The code cache was warm for these runs. The figures with it cold (the first boot of a fresh disk) are in parentheses.

| Workload | os.net | Stock, optimised |
|---|---:|---:|
| AngleSharp: parse the HTML | 330 ms (430) | 175 |
| AngleSharp.Css: every computed style | 1,152 (1,258) | 537 |
| Prototype: parse the HTML / parse the CSS / every style | 0.95 / 3.1 / 2.6 (5.6 / 13.1 / 17.0) | 5.6 / 13.9 / 6.3 |
| Fonts: load the font | 12 (54) | 23 |
| **Fonts: first shaping call** | **1,786 (1,753)** | 153 |
| Fonts: wrapping layout / outlines | 8.1 / 2.1 (82 / 15) | 52 / 23 |

## Findings

1. **The prototype runs at stock .NET's speed in the guest:** 1.1–1.3 times for styling. Sealed types, arrays indexed by atom and plain loops avoid exactly the costs os.net still has: interface, virtual and delegate calls (Runtime-Perf-Plan.md §9–§10).
2. **AngleSharp.Css runs at 2.6 times stock.** It is interface-based throughout, its values are boxed, and every computed style is a fresh object graph.
   - Its standard API recomputes the cascade from the root for every element, which is what costs 1 s and 261 MiB.
   - Its best API is still 49 times slower than the prototype and allocates 19 times as much.
   - Its allocations caused collections of up to 46 ms during the run (the shell's `gc` report).
3. **The ancestor filter is worth 2.4 times for styling and for restyling** on this page. Its cost is a counter per atom, updated as the walk enters and leaves an element.
4. **Sibling style sharing almost never applies:** 11 of 2,843 elements. Blink (2017) and WebKit (2025) removed it in favour of a cache keyed by the set of matched declarations; Ladybird keeps a cache of the 16 most recently styled elements. Plan for a cache of matched properties, not sibling sharing.
5. **Parsing in the guest is 2.9 times stock,** where styling is 1.1 times. Parsing interns names through `Dictionary<string, int>`, whose lookups are interface calls on os.net (`dict.string.lookup`: 44 ns against 5 ns). An atom table of our own, with a hash computed inline over spans, removes this.
6. **SixLabors.Fonts shaping is usable.** `TextShaper.Shape` into a `TextShapingBuffer` is public in 3.2.1 and gives glyph ids, clusters, advances and offsets without layout. It runs at 2.1 times stock (0.18 µs per character in the guest) and allocates nothing. 2.1.3 has no such API.
7. **The package's own text layout doesn't fit.** It allocates 5.8 MiB per 10,000 characters, and its model (blocks of text with placeholders) is not CSS inline layout. Use its shaping, its Unicode data (`CodePoint.GetLineBreakClass`, `GetBidiClass` are public) and its outlines; write the line layout ourselves.
8. **The first shaping call costs 1.8 s in the guest, against 153 ms on stock .NET, whether the code cache is warm or not.** So it is not JIT compilation that the cache would keep. The candidates are code the cache cannot name (E24: generic canonical forms, signatures with modifiers) and class constructors over large tables. It needs a profile (`profile start|report`) before the package is adopted.
9. **SixLabors.Fonts 3.x enforces a licence key at build time, which excludes it (OS-Plan §5.4).**
   - Release builds fail without one (`SixLabors.Fonts.targets`); Debug builds only warn. `FontSpike` was built as Debug for this reason. The package's code is precompiled, so its timings are not affected.
   - The licence text grants Apache 2.0 to open-source consumers, and the build warning mentions assembly-scoped community keys.
   - os.net uses only licences with no further conditions, so the package is not used, and `FontSpike` was removed from this directory after the measurements.
10. **Code this project writes starts fast.** The prototype's first runs take 1–3 ms with the code cache warm. AngleSharp's take hundreds of milliseconds, and the cache only partly helps them.

## Running it

- Stock .NET:
  ```
  dotnet build 4-apps/ui/tests/spikes/u1-html/HtmlSpike -c Release
  DOTNET_TieredCompilation=0 dotnet build/bin/HtmlSpike/Release/net11.0/htmlspike.dll [SCALE] [ITERATIONS]
  ```
- `htmlspike SCALE ITERATIONS parse` (`MODE=parse` for the guest script) runs only the prototype's parser against the engine's (UI-Engine-Plan.md U1.1).
- The guest: `4-apps/ui/tests/spikes/u1-html/HtmlSpike/run-guest.sh` needs `build/osnet-system.iso` and `build/osnet-disk.img`. It writes `.tmp/u1-spike/serial.log`. `KEEP=1` keeps the disk and its code cache between runs; the apps are copied onto it every time.
