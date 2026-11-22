# Social-link QR art (MS-110)

One PNG per social link, exactly **one pixel per QR module** (version 3 = 29×29, version 2 =
25×25, no quiet zone). `tools/ms/qr_rules.py` scales each one by 3 (nearest neighbour), adds a
4-module white quiet zone, and writes the result to `Assets/Resources/Qr/qr_<link>.png` in the
generated project. All five use the same scale; the smaller code simply comes out smaller. The UI
is authored at 480×270 and shown 2× at 960×544, so a texel is two screen pixels: the 29-module
codes are 111 units (222 pixels) and the 25-module code is 99 units (198 pixels).

| File | Menu item | URL the code encodes |
|---|---|---|
| `ms_discord.png` | Discord | `https://discord.com/invite/9kjbKjT5WS` |
| `ms_reddit.png` | Reddit | `https://www.reddit.com/r/MonsterSanctuary/` |
| `ms_twitter.png` | X | `https://x.com/moi_rai_` |
| `ms_tiktok.png` | TikTok | `https://www.tiktok.com/@moi_rai_games_` |
| `ms_steam.png` | Steam | `https://store.steampowered.com/developer/moirai` |

Notes:

- Keep the file names — the rule keys on them. Replace a PNG in place to change a code.
- Pure black/white only: the rule rejects grey pixels, non-square images, and sizes that are not a
  QR module count. Crop away any quiet zone before committing; the rule adds its own.
- The URL the popup opens with **Open in browser** is the payload of the code, so if you replace a
  code with one that points somewhere else, update `LinkUrls` in `tools/unity/QrPopup.cs` too.
- These are original QR encodings of public links and may be committed here.
