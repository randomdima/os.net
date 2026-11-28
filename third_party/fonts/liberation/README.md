# Liberation fonts (vendored)

The UI engine's default fonts (UI-Engine-Plan.md §4.6): Liberation Sans Regular, Bold, Italic and Bold Italic, and Liberation Mono Regular, version 2.1.5. They are the TrueType files Fedora ships in `liberation-sans-fonts-2.1.5` and `liberation-mono-fonts-2.1.5`, built from the [upstream sources](https://github.com/liberationfonts/liberation-fonts), and they are unmodified.

They are metric-compatible with Arial and Courier New, so pages written for those lay out the same. They have TrueType outlines (`glyf`) and `kern`, `GPOS`, `GSUB` and `GDEF` tables (Liberation Mono has no `kern`).

| File | SHA-256 |
|---|---|
| `LiberationSans-Regular.ttf` | `76d04c18ea243f426b7de1f3ad208e927008f961dc5945e5aad352d0dfde8ee8` |
| `LiberationSans-Bold.ttf` | `788abee4c806d660e8aee46689dd8540cd4bb98da03dcc9d171ce3efd99a9173` |
| `LiberationSans-Italic.ttf` | `e5bae5c4cde31f22142753855f4f8fb86da6ff39955ed3c0a11248b0d16948b0` |
| `LiberationSans-BoldItalic.ttf` | `698da70fc191cc5f33ad4d6d3fe830fe4624b898ea2e3169955928b7c491f1ee` |
| `LiberationMono-Regular.ttf` | `f2b83c763e8afd21709333370bed4774337fae82267937e2b5aea7e2fbd922c1` |

Licensed under the SIL Open Font License 1.1 (`LICENSE`, the packages' license file). The Reserved Font Names are "Liberation", "Arimo", "Tinos" and "Cousine". Further families and scripts are added later as files beside these.
