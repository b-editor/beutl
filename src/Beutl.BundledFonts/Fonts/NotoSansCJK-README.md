# Noto Sans JP, KR and SC

Source: https://github.com/google/fonts/tree/ba5b6e57f9ba58c967fbe54dafb5eaa12fcc77c9/ofl, where each family is one
variable font: `notosansjp/NotoSansJP[wght].ttf`, `notosanskr/NotoSansKR[wght].ttf` and `notosanssc/NotoSansSC[wght].ttf`.
Their SHA-256 hashes are in `build/fonts/prepare_noto_sans_cjk.py`.

The bundled fonts go from Regular to Bold and start at Regular, while upstream goes from Thin to Black and starts at Thin.
Glyphs, characters and OpenType features are the same. One variable font takes less than half the room of the four static
files it replaces. The fonts are licensed under the adjacent `NotoSansCJK-LICENSE.txt` (SIL Open Font License 1.1).

| Bundled file | SHA-256 |
| --- | --- |
| `NotoSansJP-Variable.ttf` | `f6623fc4b694605fafd81bce63435b00b09c4610af2833753d19524c295721a0` |
| `NotoSansKR-Variable.ttf` | `62e000d5acd3274fbece6721c781a323f46358a8c8124a2b018c2d4b4676086a` |
| `NotoSansSC-Variable.ttf` | `be4527611cfc87a0f5ff164dc95db8d1da8865898a109a83ccfda28237192821` |

To reproduce with Python and fontTools 4.60.1, download the pinned upstream fonts and run this for each family:

```shell
python build/fonts/prepare_noto_sans_cjk.py 'NotoSansJP[wght].ttf' src/Beutl.BundledFonts/Fonts/NotoSansJP/NotoSansJP-Variable.ttf
```
