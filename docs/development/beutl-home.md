# The Beutl home

Beutl keeps everything it writes for a user in one folder, `~/.beutl` or the folder that `BEUTL_HOME` names. What is in it is grouped by what losing it means.

| Folder | What it holds | When it is lost |
|---|---|---|
| `materials`, `templates`, `nodeTemplates`, `project-templates`, `luts`, `sideloads`, `proxies` | Files that users add or open | The user's files are gone |
| `config` | Settings, preferences, shortcuts, output presets, dock layouts | Beutl starts with its defaults |
| `state` | Agent threads, paired phones, the browser's profile, the state of settings sync, accepted licenses | This computer's data is gone; it is of no use on another one |
| `components` | CEF and Node.js | Beutl downloads them again |
| `extensions/<package ID>` | What an extension keeps, from `BeutlEnvironment.GetExtensionDirectoryPath` | Up to the extension |
| `packages`, `packageSource` | Installed extensions and their packages | They have to be installed again |
| `cache` | Results of checks, model lists, prepared updates | Beutl makes it again |
| `log`, `tmp` | Logs, downloads under way | Nothing |

`HomeLayout` in `Beutl.Core` lists the entries of `config`, `state`, `components` and `cache`. Code asks it for their paths:

- `HomeLayout.GetPath(HomeLayout.Settings)` gives the path in the current home, and `GetPath(home, entry)` in a given one. Do not join these names to the home yourself, in tests either: a home from an earlier version has them in another place.
- A new file or folder of the app is a new entry there, in one of the four folders. Do not add anything directly to the home.

## What stays directly in the home

- **What released extensions and SDKs look for by path:** `extensionsSettings.json`, `ffmpeg` and `sideloads`, and the folders that extensions made for themselves.
- **What builds of Beutl with and without this layout share:** the sign-in (`user*.json`), the installed packages with `installedPackages.json`, `packageChanges.json`, `nuget.config` and their locks, `live-mcp-token.json` and `agent-hosts`. Two copies of the sign-in would end it: a refresh token is valid once, and the server ends the sign-in of a computer that presents a used one.
- **Materials**, whose files projects refer to by absolute paths.

## The record of the layout

`state/home-layout.json` lists the entries that are in their folders. A home that has entries directly in it and no such file is from an earlier version and is used as it is. A home with neither is new and gets the layout. The file keeps a home from being taken for an old one after an earlier version has run on it.
