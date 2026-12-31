# The Beutl home

Beutl keeps everything it writes for a user in one folder, `~/.beutl` or the folder that `BEUTL_HOME` names. What is in it is grouped by what losing it means.

| Folder | What it holds | When it is lost |
|---|---|---|
| `materials`, `templates`, `nodeTemplates`, `project-templates`, `luts`, `sideloads`, `proxies` | Files that users add or open | The user's files are gone |
| `config` | Settings, preferences, shortcuts, output presets, dock layouts | Beutl starts with its defaults |
| `state` | Agent threads, paired phones, the browser's profile, the state of settings sync, accepted licenses, exports that linked computers make for this one and it for them | This computer's data is gone; it is of no use on another one |
| `components` | CEF, Node.js, ONNX Runtime, and the models that remove backgrounds and write down speech | Beutl downloads them again |
| `extensions/<package ID>` | What an extension keeps, from `BeutlEnvironment.GetExtensionDirectoryPath` | Up to the extension |
| `packages`, `packageSource` | Installed extensions and their packages | They have to be installed again |
| `cache` | Results of checks, model lists, prepared updates, what linked computers have sent, the hashes of files that were sent to them, the mattes of removed backgrounds outside of projects, the pictures of the last notifications, frames of scenes that were rendered to be played later | Beutl makes it again, or the other computer sends it again |
| `log`, `tmp` | Logs, downloads under way | Nothing |

`HomeLayout` in `Beutl.Core` lists the entries of `config`, `state`, `components` and `cache`. Code asks it for their paths:

- `HomeLayout.GetPath(HomeLayout.Settings)` gives the path in the current home, and `GetPath(home, entry)` in a given one. Do not join these names to the home yourself, in tests either: a home from an earlier version has them in another place.
- A new file or folder of the app is a new entry there, in one of the four folders. Do not add anything directly to the home.

## What stays directly in the home

- **What released extensions and SDKs look for by path:** `extensionsSettings.json`, `ffmpeg` and `sideloads`, and the folders that extensions made for themselves.
- **What builds of Beutl with and without this layout share:** the sign-in (`user*.json`), the installed packages with `installedPackages.json`, `packageChanges.json`, `nuget.config` and their locks, `live-mcp-token.json` and `agent-hosts`. Two copies of the sign-in would end it: a refresh token is valid once, and the server ends the sign-in of a computer that presents a used one.
- **Materials**, whose files projects refer to by absolute paths.

## The record of the layout

`state/home-layout.json` lists the entries that are in their folders. The file keeps a home from being taken for an old one after an earlier version has run on it.

## The home of an earlier version

`HomeLayoutMigration` moves the entries when the application starts, before the settings are read. It only renames, and it moves nothing while another process of Beutl runs or a window is open on the home; what cannot be moved is used where it is, and the next start tries again.

- The files of `config` are copied, so that builds without the layout still start with the user's settings. Neither side sees what the other changes from then on.
- Such builds do not find the rest: they begin with no agent threads, paired phones or browser profile, and download CEF and Node.js again. What they write directly in the home is not taken over.
- Paths of sent files in transcripts of agent threads still name the old folder. `HomeLayout.ResolveFormerPath` finds the files.

When builds without the layout are out of use, the entries that such builds share can go into the folders as well: add them to `HomeLayout`, and the next start moves them. The copies of the settings files need a step that deletes them, as `HomeLayout` has their entries already.
