# Sources for Media Assets

Recipes were run in December 2026. APIs change: when an answer differs from this page, read the source's current documentation instead of guessing. The examples need a POSIX shell, `curl`, and `jq`; any other HTTP client works as well. URL-encode search words.

```bash
get() { curl -fsSL --retry 2 -m 120 -A 'media-asset-sourcing/1.0' "$@"; }
```

`-o` overwrites an existing file, so give each download a new name.

These are sources that were tested, as examples and as a fallback. They are **not** a ranking, and they cover some subjects badly: the sources that work without a key are strong in archive, science, and amateur material. Search the web for places that fit the project first, and combine them with these.

| Kind | Tested here |
| --- | --- |
| Sound effect, music | Openverse, OpenTracks, 効果音ラボ, Internet Archive; for music on YouTube also its Audio Library, which the user opens in YouTube Studio |
| Photo, illustration | Openverse, Wikimedia Commons; Pexels, Pixabay, Unsplash in the browser or with a key |
| Video | Pexels, Pixabay, Mixkit, Coverr; NASA, Internet Archive, Wikimedia Commons, YouTube with the Creative Commons filter |
| A specific web video | yt-dlp |
| Icon, font | Iconify; Fontsource, Google Fonts repository |
| 3D model, HDRI, texture | Poly Haven, ambientCG |

## Openverse: audio and images

Searches Freesound, Jamendo, Wikimedia, Flickr, rawpixel and others. No key. At most 20 results per page, 100 requests per minute, and 1000 per day.

```bash
get 'https://api.openverse.org/v1/audio/?q=whoosh&license=cc0,pdm,by&length=shortest&page_size=20' |
  jq -r '.results[] | [.id, .title, .license, (.duration // 0) / 1000, .creator, .foreign_landing_url, .url] | @tsv'
get 'https://api.openverse.org/v1/images/?q=mountain+sunrise&license=cc0,pdm&aspect_ratio=wide&size=large&page_size=20' |
  jq -r '.results[] | [.title, .license, .width, .height, .source, .thumbnail, .url] | @tsv'
```

- `license` takes `cc0`, `pdm`, `by`, `by-sa`, `by-nc`, `by-nc-sa`, `by-nd`, `by-nc-nd`. `license_type=commercial` also returns `by-nd`.
- Search `license=cc0,pdm` first, then `by`. Each result has a ready `attribution` text, `license_version`, and `license_url`.
- Audio `length`: `shortest` (up to 30 s), `short` (30 s to 2 min), `medium` (2 to 10 min), `long`. `duration` is in milliseconds.
- `category=music` works. Do not use `category=sound_effect`: Freesound items have no category, so it hides nearly all of them.
- Freesound links are 128 kbit/s MP3 previews, good enough for most effects under other sound. The original needs a Freesound account.
- `filetype` can be wrong (`mp32`, `ogx`), and Jamendo links have no file name. Name the file by what `file` reports.
- For images, `width` and `height` describe the original, but `url` can be a smaller copy: rawpixel delivers 1024 px and StockSnap 960 px. Measure the download. For the full size open `foreign_landing_url`.
- Openverse does not verify licenses. A published product built on its API has to say that it was made using Openverse and is not endorsed by it.

## OpenTracks and 効果音ラボ: Japanese music and sound effects

Both are free for commercial and monetized videos, allow editing, and need no credit. Their pages are in Japanese (OpenTracks also in other languages), and they suit Japanese-style videos, games, and streams.

| | OpenTracks (until 2026 DOVA-SYNDROME) | 効果音ラボ (Sound Effect Lab) |
| --- | --- | --- |
| Content | About 19,500 music tracks and 1,300 effects, MP3 | Effects and voices by category, MP3 |
| Where | `https://opentracks.com/bgm/search`, track page `/bgm/detail/<number>` | `https://soundeffect-lab.info/sound/button/`, also `battle`, `anime`, `various`, `machine`, `environment`, `animal` |
| Not allowed | Music as the main content of a video, political or religious works without the composer's consent | Works with an age limit other than for horror, templates and other material that is passed on |

OpenTracks manages its music on YouTube itself and reports that foreign societies sometimes claim it by mistake; the user can dispute that. The same effects on Niconi Commons have other terms.

## Wikimedia Commons: images, video, audio, SVG

No key. The search is often busy and then answers status 200 with `error.code` = `cirrussearch-too-busy-error`: wait some seconds and try again. Search first, then read the files' details.

```bash
get -G 'https://commons.wikimedia.org/w/api.php' -d action=query -d format=json -d list=search -d srnamespace=6 -d srlimit=5 \
  --data-urlencode 'srsearch=ocean waves filetype:video' | jq -r '.error.code // empty, (.query.search[]?.title)'
get -G 'https://commons.wikimedia.org/w/api.php' -d action=query -d format=json -d prop=imageinfo \
  --data-urlencode 'titles=File:Waves at Hikkaduwa beach, Sri Lanka.webm' --data-urlencode 'iiprop=url|size|mime|extmetadata' \
  --data-urlencode 'iiextmetadatafilter=LicenseShortName|LicenseUrl|Artist|Restrictions' |
  jq '.query.pages[].imageinfo[0] | {url, width, height, duration, mime, license: .extmetadata.LicenseShortName.value, artist: .extmetadata.Artist.value}'
```

`filetype:` takes `bitmap`, `drawing` (SVG), `video`, or `audio`. `Artist` contains HTML. Video is WebM or Ogg. Many files are CC BY-SA. `Restrictions` names trademark or personality rights.

## YouTube and other video sites: yt-dlp

`yt-dlp` reads YouTube, Vimeo, SoundCloud, Bilibili, niconico, and many other sites. If the host application has its own download tools, such as the `ytdlp_` tools of Beutl's yt-dlp extension, prefer them: they also keep a history and can place the file. Update yt-dlp before you look for another reason when a download fails. For YouTube it also needs a JavaScript runtime (`deno`, or `--js-runtimes node`); without one, formats are missing. Merging video and audio needs FFmpeg.

**Search, only videos marked Creative Commons** (`sp=EgIwAQ%3D%3D` is that filter):

```bash
yt-dlp --flat-playlist --playlist-end 10 --print '%(id)s | %(title)s | %(duration)s | %(channel)s' \
  'https://www.youtube.com/results?search_query=ocean+waves+drone&sp=EgIwAQ%3D%3D'
```

`ytsearch10:words` searches without the filter.

**Read the license and the owner before downloading:**

```bash
yt-dlp --skip-download --print '%(title)s | %(uploader)s | %(license)s | %(webpage_url)s | %(duration)s' 'https://www.youtube.com/watch?v=-U5_GOl4Uhc'
```

**Download only the needed part,** as H.264 and AAC in MP4, which opens nearly everywhere:

```bash
yt-dlp --no-playlist -t mp4 --download-sections '*5-12' --write-info-json -P resources/video -o '%(id)s_%(section_start)s-%(section_end)s.%(ext)s' 'https://www.youtube.com/watch?v=-U5_GOl4Uhc'
```

- `-t mp4` prefers H.264 over a higher resolution in another codec. For 1440p or 2160p choose a format with `-F` and `-f`, and expect VP9 or AV1.
- The ends of a section are not exact to the frame. Take some seconds more and cut in the editor, or add `--force-keyframes-at-cuts`, which encodes again.
- Sound only: `-x --audio-format m4a`.
- `.info.json` holds title, uploader, page, and license for `credits.json`. Delete it afterwards: it can contain personal information.

The license field: `Creative Commons Attribution license (reuse allowed)` is CC BY from the uploader, who is not always the owner. `NA` on YouTube is the standard license without permission to reuse. SoundCloud shows `all-rights-reserved` or a CC code. YouTube's terms allow downloads only where the service offers them or with permission, so mention that for other people's videos. A video that only serves as a reference for timing or style stays out of the published work.

Use `--cookies-from-browser` only when the user asked for it.

## Internet Archive: old films, recordings, music

No key. Uploaders set the licenses themselves, and many are wrong, so judge the item. Old US government and educational films are the strong point.

```bash
get -G 'https://archive.org/advancedsearch.php' --data-urlencode 'q=mediatype:movies AND licenseurl:*publicdomain* AND title:(ocean)' \
  -d 'fl[]=identifier' -d 'fl[]=title' -d 'fl[]=licenseurl' -d rows=10 -d output=json | jq -r '.response.docs[] | [.identifier, .title, .licenseurl] | @tsv'
get 'https://archive.org/metadata/how-wet-was-my-ocean-1940' |
  jq -r '.metadata.licenseurl, (.files[] | select(.name | test("\\.(mp4|mpeg|ogv|mp3|flac|wav)$")) | [.name, .size, .length, .width] | @tsv)'
```

The file is at `https://archive.org/download/<identifier>/<name>`, with the name URL-encoded. FFmpeg can cut a part without downloading everything: `ffmpeg -ss 60 -t 10 -i <url> -c copy part.mp4`. The page of the item is `https://archive.org/details/<identifier>`. Use `mediatype:audio` for sound.

## NASA: space, earth, aircraft, rockets

No key. NASA media are generally not copyrighted in the United States. Name NASA as the source, do not suggest an endorsement, and do not use the insignia. Items with a named third party, music in finished videos, and recognizable people need their own permission.

```bash
get 'https://images-api.nasa.gov/search?q=earth%20rotation&media_type=video&page_size=10' |
  jq -r '.collection.items[].data[0] | [.nasa_id, .title, .center, (.secondary_creator // "")] | @tsv'
get 'https://images-api.nasa.gov/asset/GSFC_20150729_Yarkovsky_m11964_Effect' | jq -r '.collection.items[].href' | sed 's/^http:/https:/; s/ /%20/g'
```

`~orig` is the full version and can be very large; `~medium` and `~small` are for a first look. `media_type` is `image`, `video`, or `audio`.

## Iconify: icons as SVG

No key. More than 200 icon sets, each with its own license. Take all icons of one project from one set.

```bash
get 'https://api.iconify.design/search?query=play&limit=32' | jq -r '.icons[]'
get 'https://api.iconify.design/collection?prefix=lucide&info=true' | jq '.info | {name, license, author}'
get -o play.svg 'https://api.iconify.design/lucide/play.svg?height=512&color=%23ffffff'
```

Without `color`, the icon uses `currentColor`, which many programs draw black. `simple-icons` and `logos` hold brand logos: the file is free, the trademark is not. Convert to PNG at the final size when the program does not open SVG.

## Fonts: Fontsource and the Google Fonts repository

No key. Check the installed fonts first. Nearly all are under the OFL, which allows commercial use and embedding.

```bash
get 'https://api.fontsource.org/v1/fonts?family=Inter' | jq -c '.[] | {id, license, category, weights, subsets}'
get -o Inter-Bold.ttf "$(get 'https://api.fontsource.org/v1/fonts/inter' | jq -r '.variants["700"].normal.latin.url.ttf')"
get 'https://api.github.com/repos/google/fonts/contents/ofl/notosansjp' | jq -r '.[] | [.name, .size, .download_url] | @tsv'
```

Fontsource files hold **one subset** (`latin`, `cyrillic`, `japanese`), and characters outside it fall back to another font. The `japanese` subset has about 6900 characters including Latin, but lacks some used in names, such as 髙. For Japanese, Chinese, or Korean, and for text in several scripts, take the complete file from the Google Fonts repository (`ofl/<family in lower case without spaces>`), together with `OFL.txt`. `Name[wght].ttf` is a variable font with all weights. Check that the font has the characters of the text.

## Poly Haven: 3D models, HDRIs, textures

No key, everything CC0. It wants a User-Agent and asks that users are told where the assets came from.

```bash
get 'https://api.polyhaven.com/assets?type=models&categories=furniture' | jq -r 'to_entries[] | [.key, .value.name, .value.polycount] | @tsv' | head -20
mkdir -p ArmChair_01 && get 'https://api.polyhaven.com/files/ArmChair_01' |
  jq -r '.gltf["1k"].gltf | [.url, (.url | split("/") | last)], (.include | to_entries[] | [.value.url, .key]) | @tsv' |
  while IFS="$(printf '\t')" read -r url file; do mkdir -p "ArmChair_01/$(dirname "$file")"; get -o "ArmChair_01/$file" "$url" || { echo "FAILED: $file"; break; }; done
```

`type` is `models`, `hdris`, or `textures`. A glTF model is several files: keep the `include` paths, or the model has no geometry or textures. After `FAILED`, run the whole command again. HDRIs are at `.hdri["2k"].hdr.url`. 1k or 2k is enough for most shots.

## ambientCG: textures

No key, everything CC0.

```bash
get 'https://ambientcg.com/api/v2/full_json?type=Material&q=wood&limit=5&include=downloadData' |
  jq -r '.foundAssets[] | .assetId as $id | .downloadFolders.default.downloadFiletypeCategories.zip.downloads[] | select(.attribute == "2K-JPG") | [$id, .size, .downloadLink] | @tsv'
```

The ZIP holds color, normal, roughness, and displacement maps. `NormalGL` and `NormalDX` differ in the direction of green; glTF and OpenGL need `NormalGL`. Extract archives into a new, empty folder.

## Stock sites: Pexels, Pixabay, Unsplash, Mixkit, Coverr

For polished photos and footage of people, food, offices, cities, or products. They can be searched without an account.

| Site | Search page | Plain request |
| --- | --- | --- |
| Pexels (photo, video) | `https://www.pexels.com/search/videos/<words>/`, `https://www.pexels.com/search/<words>/` | 403, use the browser |
| Pixabay (photo, illustration, video, sound) | `https://pixabay.com/videos/search/<words>/` | 403, use the browser |
| Unsplash (photo) | `https://unsplash.com/s/photos/<words>` | 200 |
| Mixkit (video, music, sound effects) | `https://mixkit.co/free-stock-video/<word>/`, `https://mixkit.co/free-sound-effects/<word>/` | 200 |
| Coverr (video) | `https://coverr.co/s?q=<words>` | 200 |

How it went with Pexels: the search page opened in the browser, each result has a page `/video/<title>-<id>/` with a "Free download" button, and the button leads to a file on `videos.pexels.com`, which `curl` can fetch. The file name said 4096x2160 and the file was 2732x1440, so measure it.

- A page can hold the same button twice, one of them hidden for small screens. Click the one that is visible on the screenshot.
- Pexels allows free use and changes without credit, but not passing on unaltered copies. Its terms forbid automated data collection and bulk copying.
- Mixkit has free and restricted items. The page of the item says which applies.

Pexels, Pixabay, and Unsplash also have an API with a free key, which is the right way for many files. Use a key only when the user provides it, for example in an environment variable, and never write it into files or the report. The API requests were not run for this page: https://www.pexels.com/api/documentation/, https://pixabay.com/api/docs/, https://unsplash.com/documentation.
