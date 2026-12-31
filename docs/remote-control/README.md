# Remote control protocol

The protocol the Beutl mobile app ([b-editor/beutl-mobile](https://github.com/b-editor/beutl-mobile)) uses to control
the desktop app. The desktop is the **host**; the phone is the **client** and always starts a connection. The desktop
apps of one account use the same protocol with each other: the one that starts a connection is then the client (see
[Other computers](#other-computers)). What this document says about a phone also holds for such a computer, except
where it says otherwise.

- Reference implementation: `src/Beutl.RemoteControl` (C#). `RemoteClient` is the client side the mobile apps follow.
- Message types: [`protocol.schema.json`](protocol.schema.json), generated from the C# types. Generate the Swift and
  Kotlin types from it. Do not edit it by hand; see [Changing the protocol](#changing-the-protocol).

The protocol has four layers. Each is independent of the one below it.

| Layer | Job |
|---|---|
| Transport | Carries text frames in order: the Beutl Web relay, or a WebRTC DataChannel. |
| Handshake and encryption | Authenticates both devices and seals every later frame. |
| Session | Numbers messages so a session survives reconnects and moves between transports. |
| JSON-RPC 2.0 | Requests, responses and notifications, after an `initialize` that agrees on a version and features. |

## Transports

A transport carries **frames**: one JSON object per transport message, as UTF-8 text. It must deliver frames in order
or end; it never reorders or silently drops a frame. Two transports exist:

- **Beutl Web relay.** Always available while the desktop is signed in to the account. The relay forwards frames
  between the two devices without reading them. It is used for the project list, threads and notifications.
- **WebRTC DataChannel.** While a project is open on the phone, the session moves to a reliable, ordered DataChannel
  on the same peer connection as the preview stream, for lower latency. It works over TURN-only paths like the
  preview does.

Two linked computers also open a [direct connection](#direct-connection) for the contents of files. It carries no session.

Moving between them is the same operation as reconnecting: the client runs a new handshake on the new transport and
resumes its session there (see [Sessions](#sessions)). Nothing is lost, and the old transport is released.

A JSON-RPC message (the `body` below) may be at most 128 KiB of UTF-8 (`RemoteProtocol.MaxMessageBytes`). Sealed and
wrapped for the relay, it stays under the 256 KiB a DataChannel message may have. Methods page or split anything
larger. A side refuses to send a larger message; a host whose result would be too large answers `-32603` instead.

### Beutl Web relay

`GET /api/v3/remote/relay` upgrades to a WebSocket into a relay for the signed-in account (the same `Authorization`
and, for native sign-in, `DPoP` headers as other API calls). The query names the device:
`role` (`host` for a desktop, `client` for a phone), `key` (its public key, see [Keys](#keys)), `name`, `platform`
and `version`, each at most 100 characters. The relay does not look at the role when it forwards a frame, so a desktop
reaches another desktop on the socket that it has open as a host. Implementation: beutl-web
`packages/api/src/remote/relay.ts`.

The relay addresses a device by its key **fingerprint**. Messages are JSON text, at most 512 KiB:

| Direction | Message |
|---|---|
| relay → device | `{"type":"peers","peers":[{role,key,fingerprint,name,platform,version}]}`: the other online devices of the account, sent whenever they change. |
| device → relay | `{"type":"frame","to":<fingerprint>,"connection":<id>,"frame":<frame text>}` |
| relay → device | `{"type":"frame","from":<fingerprint>,"connection":<id>,"frame":<frame text>}` |
| device → relay → device | `{"type":"close","to"/"from":<fingerprint>,"connection":<id>}`: ends one connection. |
| relay → device | `{"type":"unreachable","to":<fingerprint>,"connection":<id>}`: the receiver is not online. |

A **connection** is one transport: the phone picks a new ID (1 to 64 characters of `A-Za-z0-9_-`) for each attempt,
and the first frame on it is a `hello`. A device that leaves the `peers` list ends all its connections. A device that
connects again replaces its earlier socket (close code 4000); an account may have 16 devices online. A socket ends
after an hour (close code 4001) so that the device authenticates again; it reconnects and its sessions resume. The relay never
reads the frames, and does not check that a socket holds its key's private key: the handshake does.

A device can be back before the relay has seen its old socket close. It never leaves the list then, and its peers would
wait on connections that are gone. So once its new socket is open, it sends `close` for each connection that the old one
had; for a connection that the peer has ended already, that does nothing.

#### Published devices

Opening the relay socket also **publishes** the device: Beutl Web records its role, key, fingerprint and labels for
the account, and updates them each time it connects. The record stays while the device is offline, so a phone can
list desktops it cannot reach right now and knows their keys before it connects.

| Request | Result |
|---|---|
| `GET /api/v3/remote/devices` | `{"devices":[{role,key,fingerprint,name,platform,version,createdAt,lastSeenAt}]}`, most recently seen first. `name` is the one the user gave the device, or else the one it connects with. |
| `PATCH /api/v3/remote/devices/{fingerprint}` | Gives a device a name: `{"name":"Studio PC"}`, 1 to 100 characters. The relay's `peers` still have the name the device connects with. |
| `DELETE /api/v3/remote/devices/{fingerprint}` | Forgets a device (`204`, or `404` with `remoteDeviceNotFound`). It is published again the next time it connects. |

An account keeps at most 32 published devices; publishing one more forgets the device seen longest ago. Online
status comes from the relay's `peers`, not from this list.

### WebRTC DataChannel

The preview's peer connection has a negotiated, reliable and ordered DataChannel with ID 1 and label `beutl-control`
(beside `beutl-playback`, ID 0). Each text message is one frame; the phone sends the `hello`. A new offer for the same
viewer replaces the peer, and with it the channel, which ends that transport.

The phone opens that peer connection for a project with `preview/offer` (see [Playback](#playback-playback)): the
offer, the answer and the ICE candidates travel on the phone's remote-control session, over whichever transport it
uses: the relay, or a DataChannel that is already open. So no pairing code or Beutl Web preview room is involved. The
Mobile Preview tab's stream, which a browser joins with a pairing code, has the same channel.

## Keys

Every device has one long-term **P-256** key pair. The private key never leaves the device. The public key is written
as the uncompressed SEC1 point (`0x04 || X || Y`, 65 bytes) in **unpadded base64url** (87 characters). Its
**fingerprint** is the base64url SHA-256 of those 65 bytes; a person compares it when approving a device.

Each device publishes its public key through Beutl Web (see [Published devices](#published-devices)). Beutl Web only
distributes keys: the desktop trusts a phone's
key only after its user approves it on the desktop, so a compromised Beutl Web cannot add a device unnoticed. An
approved device may perform every action; there are no per-action permissions. Revoking a device on the desktop ends
its sessions at once.

On the desktop, "Control from a phone" in the Account settings turns control on and off while the relay socket stays
open to the signed-in account. Turning it off ends every phone's session and refuses every phone, approved or not, on
every transport with `control-off`; a phone can therefore tell a running desktop that does not allow control from one
that is not running. It does not affect [other computers](#other-computers). While control is on, an unknown phone's
hello gets `approval-required`, and the desktop shows a notification with Allow and Deny, naming the phone as the relay
lists it and the first 16 characters of its fingerprint. That name and the platform come from Beutl Web, so each is one
short line that never stands before the fingerprint in its text. Deny refuses the key until Beutl restarts. Signing out
closes the relay socket. The desktop keeps its key pair, the approved phones and the linked computers in
`~/.beutl/state/remote-control/` (`identity.key`, readable only by the user, and `state.json`); they are not synced
between computers.

### Other computers

Two computers of one account are **linked** once the user has agreed to it on both. From then on each trusts the
other's key as it trusts an approved phone's, so either can start a connection, and a linked computer may perform
every action. A host takes a client for a computer when the relay lists its key with the role `host`; such a key never
counts as an approved phone.

A host does not refuse a computer that it is not linked with. The handshake runs as usual, and the session that follows
can do one thing: `initialize` answers with the capability `computers.link` alone, and the one method behind it asks
the host's user for the link (see [Linking computers](#linking-computers-computers-computerslink)).

1. The user picks a computer in the Account settings of computer A, which connects to computer B and asks.
2. Both computers show the same **code**. It comes from the handshake: the first 80 bits of
   `SHA-256("beutl-remote/1 code" || 0x00 || transcript)` (see [Key derivation](#key-derivation)), written in 16
   characters of `0123456789ABCDEFGHJKMNPQRSTVWXYZ`, in groups of four. It belongs to the session, and stays the same
   when the session resumes on another transport.
3. The user allows the link on B, if the codes match. B keeps A's key and answers.
4. The user confirms on A that the codes match. Only then does A keep B's key. B shows the code until that is done.

Beutl Web only distributes keys here as well. Someone between the two computers, such as a compromised Beutl Web, has a
handshake of its own with each, so the codes differ. It could also answer A itself without asking anyone, and A cannot
tell that from a real answer. The last step is there for that reason: B then shows another code, or none. The names of
the computers come from the same source, so they are shown as one short line, and apart from the code.

Either computer can end the link. It stops trusting the other's key and ends the other's sessions at once, then tells
the other computer, or does so as soon as that one is online. The same goes for A whenever it has asked B and no link
came of it, since B may count on one: A remembers this before it asks. The task is done once an encrypted session with
the other computer does not offer `computers` any more. A `reject` is not encrypted and says nothing about that, and a
session can end for other reasons, so after either the other computer is told again later.

Receivers must check that a public key is a point on the curve before using it (an invalid point can leak the private
key through ECDH). `RemotePublicKey.TryParse` shows the check.

P-256, HKDF-SHA256 and AES-256-GCM are available without extra libraries in .NET, Apple's CryptoKit and Android.

## Handshake

The first frames on a transport are in the clear:

```text
client                                              host
  hello   { version, from, to, ephemeral, nonce } -->
          <-- welcome { ephemeral, nonce }    or    reject { reason }
```

- `version` is the **wire version**, currently `1`. It covers the framing, the key exchange and the session messages.
  A host that sees another value answers `reject` with `unsupported-version`.
- `from` and `to` are the client's and the host's long-term public keys. A host answers `wrong-host` to a hello for
  another key.
- `ephemeral` is a P-256 key pair created for this connection only; `nonce` is 32 random bytes in base64url.

The host checks whether control from a phone is allowed and then the client's key against its trust list. While
control is off, every phone's hello gets `reject` with `control-off`. An unknown phone's key gets `reject` with
`approval-required` while the desktop asks its user; the phone tries again later. A key the host will not trust gets
`untrusted`.

### Key derivation

Both sides compute three ECDH agreements (each the raw 32-byte X coordinate, as every platform's ECDH returns it):

| | Client computes | Host computes | Proves |
|---|---|---|---|
| `ee` | client ephemeral × host ephemeral | host ephemeral × client ephemeral | forward secrecy |
| `es` | client ephemeral × host static | host static × client ephemeral | only the real host holds the host key |
| `se` | client static × host ephemeral | host ephemeral × client static | only the real client holds the client key |

```text
transcript = SHA-256("beutl-remote/1" || 0x00 || clientStatic || hostStatic
                     || clientEphemeral || hostEphemeral || clientNonce || hostNonce)
               (keys as 65-byte points, nonces as 32 bytes)
keys       = HKDF-SHA256(ikm = ee || es || se, salt = transcript, info = "beutl-remote/1 keys", length = 64)
clientToHost = keys[0..32], hostToClient = keys[32..64]
```

A peer without the right private key derives different keys, so the first sealed frame it receives fails to open and
the transport is closed. There is no separate confirmation step.

### Sealed frames

Every frame after `welcome` is

```json
{ "type": "sealed", "counter": 0, "data": "<base64url ciphertext || 16-byte tag>" }
```

- AES-256-GCM with the key for that direction.
- Nonce: four zero bytes, then `counter` as a big-endian 64-bit integer.
- Associated data: the 32-byte transcript.
- `counter` starts at 0 in each direction on each transport and increases by one per frame. A receiver accepts only
  the next value, which rules out replayed, reordered and skipped frames. Any failure closes the transport; the
  session resumes on the next one.

The plaintext is one **session message**, a JSON object with a `type`.

## Sessions

A session is one logical conversation between a phone and a desktop. It outlives its transports.

The client's first sealed message on a transport is `open`; the host answers `opened`:

```json
{ "type": "open", "resume": { "session": "<id>", "received": 41 } }
{ "type": "opened", "session": "<id>", "resumed": true, "received": 17 }
```

- Omit `resume` to start a new session.
- `received` is the highest message number that side has received in order.
- `resumed: false` means the host started a **new** session, for example because it restarted or the old session
  expired. The client must fail what was in flight on the old session, send `initialize` again and **fetch its state
  again** (resync).
- A session belongs to the key that started it. Naming another device's session ID starts a new session instead.

Application messages travel as

```json
{ "type": "message", "seq": 42, "ack": 17, "body": { "jsonrpc": "2.0", ... } }
```

- `seq` numbers each side's messages on the session from 1. A receiver accepts only `received + 1`, ignores numbers it
  has already received, and closes the transport on a gap.
- `ack` acknowledges everything up to that number. Each side keeps its unacknowledged messages and, after `opened`,
  sends again every message above the peer's `received`, in order.
- `{ "type": "ack", "ack": n }` acknowledges when there is nothing else to send. The reference implementation sends one
  after 32 unacknowledged messages or 200 ms, whichever comes first.
- `{ "type": "close", "reason": "..." }` ends the session for good, as when a device is revoked.

When a transport ends, the host keeps the session for 10 minutes (`RemoteHostOptions.ResumeWindow`) for the client to
resume. A side that holds more than 4096 unacknowledged messages ends the session; the client then starts a new one
and resyncs.

Before resuming on a new transport, the client stops reading the old one, so the `received` it sends cannot change
while the host answers. The host, likewise, stops the old transport before it answers `opened`.

## JSON-RPC 2.0

`body` is a [JSON-RPC 2.0](https://www.jsonrpc.org/specification) request, notification or response object. Batches
are not used. Either side may send requests and notifications; the host mostly sends notifications (events) and the
client mostly sends requests.

### initialize

The first request on a new session, from the client:

```json
{ "jsonrpc": "2.0", "id": 1, "method": "initialize",
  "params": { "protocolVersion": 1, "minProtocolVersion": 1,
              "capabilities": ["threads", "playback"],
              "client": { "name": "Beutl for iOS", "version": "1.0" } } }
```

The host answers with the highest protocol version both speak and the capabilities both support:

```json
{ "jsonrpc": "2.0", "id": 1,
  "result": { "protocolVersion": 1, "capabilities": ["threads"],
              "host": { "name": "Beutl", "version": "2.0.0" } } }
```

- Both sides use only that version and those capabilities, so an older app keeps working with a newer desktop and
  the other way round. Methods built on this channel name the capability they need.
- With no version in common the host answers error `-32003` with `data: { minProtocolVersion, protocolVersion }`.
- Until `initialize` succeeds the host answers every other request with `-32002`. A resumed session is not
  initialized again.
- Readers ignore object members they do not know, so a newer peer may add optional members without a new version.

### Cancellation

`$/cancelRequest` with `params: { "id": <request id> }` asks the peer to stop a request. The peer answers the request
with `-32800`, or with its result if it had already finished.

### Error codes

| Code | Meaning |
|---|---|
| -32700, -32600, -32601, -32602, -32603 | The JSON-RPC 2.0 standard errors. |
| -32002 | Not initialized: call `initialize` first. |
| -32003 | No protocol version in common. |
| -32004 | The method needs a capability that was not negotiated. |
| -32800 | The request was cancelled. |
| -32010 | The project ID is not in the host's list. |
| -32011 | The project has no thumbnail. |
| -32012 | The project file no longer exists. |
| -32013 | Another window on the host is just opening the project. |
| -32014 | The host could not read the project; its window shows why. |
| -32015 | The host has no window to load the project in. |
| -32016 | The thread, or the tool call, is not in the project. |
| -32017 | The project is not loaded on the host; open it with `projects/open` first. |
| -32018 | The request waits for no answer: it was answered already, on the host or by another phone, or its turn ended. |
| -32019 | The thread is busy with something a message cannot wait for, such as a change of its settings. |
| -32020 | The user of the other computer did not allow the link. |
| -32021 | Contents are not, or no longer, what the client said they are; `data` is a `RemoteContentsChanged`. |
| -32022 | The host has no room for the contents; `data` is a `RemoteStorageShortage`. |
| -32023 | There is no direct connection between the two computers, or it has ended. |
| -32024 | The host has no export with the ID: it ran when the host was closed, or its day is over. |

Internal errors carry no exception text, which could name local paths.

## Methods

Each group of methods sits behind a capability that the client lists in `initialize`. A host that does not support
it leaves it out of its answer, and answers the group's methods with `-32601`. A host that supports it answers them
with `-32004` when the client did not list it. The parameter and result types are in
the schema by the names below.

### Projects (`projects`)

The project list the app opens on: the host's recent projects, most recent first, as its start screen lists them
(at most 100). Hosted repositories that are not cloned on the host are not listed.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `projects/list` | client → host | none | `RemoteProjectList` |
| `projects/thumbnail` | client → host | `RemoteThumbnailParams` | `RemoteThumbnail` |
| `projects/changed` | host → client notification | `RemoteProjectsChanged` | |
| `projects/open` | client → host | `RemoteProjectOpenParams` | `RemoteProjectOpened` |
| `projects/close` | client → host | `RemoteProjectCloseParams` | none |
| `projects/ended` | host → client notification | `RemoteProjectEnded` | |

- A `RemoteProject` carries the project's ID (the ID in its project file, or one derived from its path when the file
  cannot be read or a copy listed with it has that ID; use the listed ID in other requests), name, path, last edited time, the size,
  frame rate and length of the scene it opens with, its agent threads (not archived) and unread threads, its agent
  state (`idle`, `working`, or `needsApproval` while a turn waits for a permission or an answer), whether it is
  loaded on the host now, and a thumbnail version. A project whose file is gone stays listed with `isMissing` and
  no details.
- The host reads these from the files and caches them; it does not load the projects to list them.
- `projects/thumbnail` sends the thumbnail as a JPEG in base64, its longest side at most `maxSize` and never larger
  than the host's own (480 x 270). Pass the `version` you have: while it is current the host answers without a
  picture.
- After the client's first `projects/list`, the host sends `projects/changed` when the list changes: a project added,
  removed or reordered, a turn starting, waiting or ending, a thread added or read, a project loaded or unloaded, or a
  new thumbnail. It carries the changed entries, the removed IDs and the whole order, so the client never polls.
  A burst of changes is sent as one notification.

#### Opening a project

`projects/open` loads the project on the host without changing what its window shows: in the background, as an
agent's `open_project` does while the window shows another project, and in the background too when the window shows
none. The window's project, tabs and last opened project stay as they are. If the project is loaded already, shown
or opened by another phone, the phone joins it as it is (`joined: true`). The result carries the project's entry, its
scenes, the scene to preview (the one it opens on) and its agent threads that are not archived, at most 100
(`moreThreads` says there are more). With `threads.paging`, the list also stops at 96 KiB of encoded summaries.
When `moreThreads` is set, fetch the complete list with `threads/list` from the beginning, including archived threads.

The project stays loaded while a phone has it open, an agent turn or a command that a turn left in the background runs
in it, or the window shows it. A phone leaves it with `projects/close`, or when its session ends (the resume window has
passed); a close sent while the open is still loading counts too, and an open that fails or is cancelled holds nothing.
Once none of those holds, the host saves and unloads it after its idle timeout (Settings, "Unload idle projects"), so a
phone that reconnects within that time finds it still loaded.

While a linked computer has a project open, the host tells its user which computer that is, since nothing else on its
screen shows it. The user can end it there: the host sends `projects/ended` and closes the project for the client as
`projects/close` does. The client does not open it again until its own user asks for it.

#### Creating a project from a template (`projects.create`)

The project list's `+` action uses these methods, which extend `projects` and need the `projects.create` capability
(a host that supports it answers `-32004` when the client did not negotiate it).

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `projects/templates` | client → host | none | `RemoteProjectTemplates` |
| `projects/create` | client → host | `RemoteProjectCreateParams` | `RemoteProjectCreated` |

- `projects/templates` lists the host's built-in formats first, then its user project templates (`isUserTemplate`
  is true for a project package copied on creation). A template carries the size and frame rate its new project
  starts with.
- `projects/create` creates the project in the host's default project folder, from the template ID. `name` is the
  folder and file name; omit it to let the host choose the first free default (`Project1`, `Project2`, ...). The
  new project is opened on the host in the current window and returned as `projects/list` describes it; the host
  also sends the usual `projects/changed` notification. An unknown template, an invalid name, or a name whose folder
  already exists is refused with `-32602`.

#### Hosted repositories (`projects.hosted`)

The project list also offers the signed-in desktop account's hosted repositories that are not cloned on the host
yet. These methods extend `projects` and need the `projects.hosted` capability.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `projects/hosted` | client → host | none | `RemoteHostedRepositories` |
| `projects/hosted/open` | client → host | `RemoteHostedRepositoryOpenParams` | `RemoteProjectOpened` |

- `projects/hosted` lists the hosted repositories of the desktop's account that no recent project is a clone of,
  most recently updated first. A phone without a signed-in desktop account gets an empty list. A repository whose
  clone exists elsewhere on the desktop is only found when its path is in the recent projects list.
- `projects/hosted/open` clones the repository into the host's default project folder when no clone is found,
  choosing a free folder named after the repository, then opens its project in the background exactly as
  `projects/open` does. If the clone has several Beutl projects, the one named after the repository is opened,
  otherwise the first. The result is the new project's `RemoteProjectOpened`; the phone also receives the usual
  `projects/changed` notification. An unknown repository ID, a signed-out desktop, or a repository without a Beutl
  project is refused with `-32602`. The project stays loaded and held by the phone like one opened with
  `projects/open`, so close it with `projects/close` using the returned project ID.

### Files (`files`)

A phone and the desktop transfer files in bounded chunks: directly over the session when its transport is a WebRTC
DataChannel, or through encrypted temporary storage on Beutl Web when it runs on the relay. These methods need the
`files` capability.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `files/uploadBegin` | client → host | `RemoteFileUploadParams` | `RemoteFileTransfer` |
| `files/uploadChunk` | client → host | `RemoteFileChunkParams` | none (direct only) |
| `files/uploadFinish` | client → host | `RemoteFileFinishParams` | `RemoteFileReceived` |
| `files/downloadBegin` | client → host | `RemoteFileDownloadParams` | `RemoteFileTransfer` |
| `files/downloadChunk` | client → host | `RemoteFileDownloadChunkParams` | `RemoteFileDownloadChunk` (direct only) |
| `files/downloadFinish` | client → host | `RemoteFileFinishParams` | none |

- **Transfer.** `RemoteFileTransfer` names the `TransferId`, the mode (`direct` or `relay`), the plaintext chunk size
  (`ChunkSize`, 64 KiB) and, for relay transfers, the AES-256-GCM key and the Beutl Web URL. Direct uploads send
  base64 plaintext chunks in order (`uploadChunk`, at `Offset`), then `uploadFinish` with the whole file's SHA-256;
  the host verifies size and hash, stores the file and returns `RemoteFileReceived` with its stored ID, host path and
  metadata. Direct downloads request chunks with `downloadChunk` until `Done`, then `downloadFinish`.
- **Relay fallback.** When the session runs on the relay, `uploadBegin` returns a `relay` transfer with a key and
  `/api/v3/remote/files/{id}` URL. The phone encrypts the file with AES-256-GCM (12-byte nonce, ciphertext, 16-byte
  tag), `PUT`s it to that URL with the account's authorization, then calls `uploadFinish`; the host `GET`s and
  decrypts it. For a download the host encrypts and `PUT`s it and the phone `GET`s and decrypts it before
  `downloadFinish`. The receiver sends `DELETE` after receipt; `GET` streams the stored ciphertext so an
  interrupted download can be retried, and a one-day lifecycle rule on the `remote-transfer/` prefix expires
  abandoned objects.
- **Limits and visibility.** Uploads and relay transfers accept files up to 64 MiB so direct chunks and relay buffers
  stay bounded; direct downloads stream finished exports up to 4 GiB without buffering the whole file. Transfers belong
  to the session that began them, are removed when they finish, and their temporary local file or Web object is cleaned
  up when the session ends. `downloadBegin` only serves files the desktop offers (for example a finished export).

### Project materials (`projects.materials`)

Importing a file the phone uploaded as a project material (#48). A desktop that offers the `files` capability
stores each upload under the remote-control files directory and returns `RemoteFileReceived`; these methods need
`projects.materials` in addition to `projects`.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `materials/import` | client → host | `RemoteImportMaterialParams` | `RemoteMaterial` |

- **Import:** `materials/import` copies the received file named by `fileId` (the ID from `files/uploadFinish`) into
  the project's `resources/materials` folder, using a unique file name when one exists. It returns the material's ID
  (its file name), display name, media type, full host path and whether it is an image.
- **Boundary and retries:** the destination must resolve inside the project's own `resources/materials` folder
  without passing through a link. Repeating an import with the same project and `fileId` returns the earlier material
  instead of creating another copy.
- **Attaching to a message:** a material's `path`, `name` and `mediaType` can be passed in
  `RemoteThreadSendParams.files` to `threads/send` (at most four). The file must be inside the project and exist on
  the host. This optional field needs the `threads.files` capability; older desktops reject file attachments while
  text and frame attachments keep working.

### Exports (`exports`)

Starting an export from the phone and following its progress (#49). The exported file is then offered through
`files/downloadBegin` with the export's `offerId`.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `exports/start` | client → host | `RemoteExportStartParams` | `RemoteExport` |
| `exports/status` | client → host | `RemoteExportParams` | `RemoteExport` |
| `exports/cancel` | client → host | `RemoteExportParams` | `RemoteExport` |
| `exports/changed` | host → client notification | `RemoteExport` | |

- **Starting:** `exports/start` exports the chosen scene of a loaded project (the opening scene when `scene` is
  absent) through a registered headless encoder to a fresh file under `remote-control/exports`. The project must be
  loaded (`-32017` otherwise).
- **Progress:** `RemoteExport` reports `state` (`running`, `completed`, `failed` or `cancelled`), completed and total
  frames, and when complete `fileName`, `mediaType` and `offerId`. The host sends `exports/changed` as the export
  progresses and when it ends. `File`/frame totals are the export's own frame count; for an audio-only format they are
  elapsed time units as reported by the exporter.
- **Receiving:** after `completed`, call `files/downloadBegin` with `offerId`. The exported file is offered with
  media type `video/mp4`; `exports/cancel` requests cancellation of a running export, and the final state is reported
  by the runner (`completed`, `failed` or `cancelled`). At most two exports run at once.
- **Retention:** completed exports are a transient result of the running desktop: offers live in memory, finished
  files become eligible for pruning after 24 hours and cleanup runs on subsequent export/status/download requests
  (at most 20 exports are retained), and files left by earlier runs are removed when cleanup runs. Download a finished
  export before restarting the desktop; a lost offer requires a new export. A finished video above the relay limit
  (64 MiB) needs a direct session to download.

### Threads (`threads`)

An agent thread as the desktop's Agent tab sees it, whoever started its turns. Events are `AgentTimelineEvent`s in
the form the desktop stores them (`src/Beutl.Agents/AgentTimeline.cs`), each wrapped in a `RemoteTimelineEntry`.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `threads/list` | client → host | `RemoteThreadListParams` | `RemoteThreadList` |
| `threads/history` | client → host | `RemoteThreadHistoryParams` | `RemoteThreadHistory` |
| `threads/subscribe` | client → host | `RemoteThreadParams` | `RemoteThreadSubscribed` |
| `threads/unsubscribe` | client → host | `RemoteThreadParams` | none |
| `threads/event` | host → client notification | `RemoteThreadEvents` | |
| `threads/rewound` | host → client notification | `RemoteThreadRewound` | (needs `threads.rewind`) |
| `threads/toolOutput` | client → host | `RemoteToolOutputParams` | `RemoteToolOutput` |

Negotiate `threads.paging` alongside `threads` in `initialize` for list pagination and history anchors.
If either peer lacks `threads.paging`, send only `projectId` to `threads/list`. The host returns the entire list
or the existing size error if the response exceeds 128 KiB. History still uses `before` without an anchor,
so compaction can move its position undetected.

- **List** — `threads/list` lists pinned threads first, then the most recently changed. With `threads.paging`, request up to `limit`
  threads (1–500, default 500). Pages also stop at 96 KiB of encoded summaries. If a single summary cannot fit,
  the host shortens its long strings with an ellipsis. Pass `next` as `after` until `next` is absent. The cursor
  identifies the last thread on the page. Refresh from the first page if the order changes or the host reports
  an unknown cursor (`-32602`).
- **History:** `threads/history` returns stored events oldest first, the newest turns first: at most `maxTurns`
  turns (10 by default), and fewer when they would not fit a message, in which case the page starts inside a turn.
  When `hasMore` is true, pass `start` as `before`. With `threads.paging`, also send back `anchor` unchanged. The anchor
  identifies the event at that position. If compaction moved the boundary, the host returns the newest page with
  `restart: true`. Discard the pages from the previous read and continue from this response. Appending new events
  leaves the boundary valid.
- **Live events:** after `threads/subscribe`, the first `threads/event` has `replace: true` and starts the latest
  turn as stored so far; replace your copy of that turn (`turnId`) with it. It can arrive before the response to
  `threads/subscribe`, so handle the thread's events from the moment you send the request. A turn too large for one
  message goes on in the next ones, without `replace`. Every later event of the thread follows,
  in order, none twice. Text and reasoning deltas that arrive within about 100 ms are joined into one. The desktop's
  own Agent tab is unaffected.
- **Background work and prediction:** linked computers negotiate `threads.background` alongside `threads` for the
  two events that belong to no stored turn: `backgroundWorkChanged` (the commands that still run in the background,
  and whether the agent waits for or may begin a turn by itself) and `nextMessagePredicted` (the message the agent
  expects the user to write next). Neither event is stored. Phones and older desktops or computers do not get them,
  live or when a subscription begins. When a subscription begins, the present background work (when there is work)
  and present predicted message (when there is one) follow the stored part, once.
- **Work that outlives a turn:** a turn can end while a command that it started goes on in the background. The command's
  `toolCallCompleted` then follows among the events of later turns, with the `turnId` of its own, so apply it to that
  turn. When the agent goes on by itself after that, a turn begins without a `userMessage`, and its `turnStarted` has
  `isContinuation: true`.
- **Rewinds:** negotiate `threads.rewind` alongside `threads` in `initialize` to be notified when the desktop rewinds
  a subscribed thread. `threads/rewound` carries `threadId`, `rewoundTurnId` and `throughTurnId` (absent when no turn
  remains in the transcript). Drop `rewoundTurnId` and every later turn before applying subsequent events. Hosts do
  not send `threads/rewound` to clients that did not negotiate `threads.rewind`.
- **Another computer:** a project can be on several computers of the user, with its threads. `threadMoved` says that the
  conversation goes on on `computer` from there, in a new session of the agent.
- **Size:** an event over 16 KiB has its large parts cut, such as a tool's input or outputs or a long text, and is
  marked `isCut`. `threads/toolOutput` returns a tool call's whole input and outputs, cut only where one message
  cannot hold them (`isComplete: false`).
- **Reconnects:** a session that resumes gets every event it missed from the session layer. After `resumed: false`,
  call `threads/subscribe` again (and `threads/history` for the newest page) and replace the turns it returns by
  their turn ID. More turns than a page holds may have ended meanwhile: while `hasMore` is set and the page does not
  reach a turn you already have, ask for the preceding page with `before` and any returned `anchor`. A page that begins inside a
  turn holds only its end. Collect the rest of the turn before replacing your copy. Events carry no
  sequence numbers: a turn is the unit a phone replaces, since the desktop compacts a
  turn's deltas into its messages once the turn ends.
- A session's subscriptions end with the session, or with `threads/unsubscribe`.

### Acting on threads (`threads.write`)

Starting threads and turns, answering an agent's permission requests and questions, and stopping turns. What the
phone does here goes through the same thread sessions as the desktop's Agent tab, so the results reach the phone as
`threads/event`s of the threads it subscribed to (the `threads` capability). A desktop that also advertises
`threads.surface` answers Generative UI cards with `threads/respondSurface`; older desktops reject it.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `agents/providers` | client → host | none | `RemoteAgentProviders` |
| `threads/create` | client → host | `RemoteThreadCreateParams` | `RemoteThreadCreated` |
| `threads/send` | client → host | `RemoteThreadSendParams` | `RemoteThreadSent` |
| `threads/respondPermission` | client → host | `RemotePermissionResponseParams` | none |
| `threads/answerQuestion` | client → host | `RemoteQuestionAnswerParams` | none |
| `threads/cancelTurn` | client → host | `RemoteThreadParams` | none |
| `threads/respondSurface` | client → host | `RemoteSurfaceResponseParams` | none (needs `threads.surface`) |
| `threads/edit` | client → host | `RemoteThreadEditParams` | `RemoteThreadSummary` (needs `threads.edit`) |
| `threads/delete` | client → host | `RemoteThreadParams` | none (needs `threads.edit`) |
| `threads/stopBackgroundTask` | client → host | `RemoteThreadBackgroundStopParams` | `RemoteBackgroundStopResult` (needs `threads.background`) |

- **Providers:** `agents/providers` lists the providers set up on the host as its Agent tab offers them, whether each
  one's CLI was found, and their models as the provider last reported them (the built-in ones before that), with the
  host's default provider and permission mode.
- **New threads:** `threads/create` makes a thread with a placeholder title, which the first message replaces, as in
  the Agent tab. The model, reasoning effort and permission mode default to the provider's model, the model's effort
  and the host's mode. The project need not be loaded.
- **Messages:** `threads/send` runs a turn exactly as one sent from the Agent tab: the same tools and project session,
  in the editor of the project's newest open Agent tab, or with no scene when no editor of the project is open. The
  project must be loaded (`-32017` otherwise; `projects/open` loads it). While a turn runs, the message waits in the
  thread's queue, as the desktop queues it (`isQueued`), and starts when that turn ends. An Agent tab that shows the
  thread shows the turn live, with its permission requests and questions. An optional `frame` attaches a phone preview
  frame: its scene time in seconds, a base64 JPEG of at most 64 KiB decoded (leaving room for base64 and text in the
  128 KiB message), and an optional marked rectangle in scene pixels from the frame's top-left. The desktop validates
  the JPEG, stores the image as a thread attachment, and includes the time and rectangle as its label and detail in the
  user message and agent context. This optional field needs the `threads.frame` capability; older desktops reject a
  frame attachment, while text-only messages keep working with `threads.write`. An optional `files` array attaches up
  to four project material files by their host paths (`RemoteThreadFileAttachment`); each must exist inside the
  project. This needs the `threads.files` capability.
- **IDs of turns:** a client can choose the ID of the turn that its message begins (`turnId`), so that it knows which
  events belong to it before the answer is there. The same message with the same ID once more, as when the answer was
  lost, begins nothing, and gets the answer of the first one.
- **Answers:** a permission request (`permissionRequested`) or a question (`userQuestionRequested`) can be answered on
  the desktop or by any phone; the first answer wins, and every side sees it resolved through its
  `permissionResolved` or `userQuestionResolved` event. The desktop's card shows the answer a phone gave. A later
  answer is refused with `-32018`. A decision the request's `options` do not list is refused with `-32602`. Answers
  to a question are keyed by question ID; a question left out is skipped.
- **Stopping:** `threads/cancelTurn` stops the running turn as the Agent tab's Stop button does; messages queued
  behind it stay queued. It does nothing when no turn runs.
- **Generative UI cards:** `threads/respondSurface` records the option applied in an `optionGallery` card (`optionId`)
  or the answers of a `form` card (`formValues` or `formSkipped: true`) as the desktop's card does, emitting the
  matching `uiSurfaceStateChanged` event to subscribers. An option's or form's action, or a card's own action, runs in
  the same call: `prompt` sends the message as `threads/send` does, and `navigateUri` opens a safe `beutl://` link on
  the desktop; either can be sent without recording state. The project must be loaded (`-32017` otherwise). The card's
  state reaches open Agent tabs and reopened threads.
- **Changing threads:** `threads/edit` and `threads/delete` are for linked computers, which show the threads in an Agent
  tab of their own, and need `threads.edit`. What `threads/edit` does not name stays as it is, and its answer is the
  thread as it is then. The agent, the model and the permission mode do not change while a turn runs, and a thread is not
  deleted then (`-32019`).
- **Stopping a background command:** `threads/stopBackgroundTask` is for linked computers that negotiated
  `threads.background`, and names the project, thread, turn and tool call of one command that still runs in the
  background (or in its turn). The result is `unavailable` when no such command runs, `requested` when the host asked
  its agent to stop it (its end follows as a `toolCallCompleted` event), or `unsupported` when the agent provider
  cannot stop it. An older desktop or computer without the capability refuses the method, and the linked computer
  answers `unsupported` in turn.

### Playback (`playback`)

The phone's own playback of a project it opened (`projects/open`), and the WebRTC stream that shows it. The phone's
playhead is independent of the desktop's: playing, seeking and stepping on the phone never move the desktop's playhead
or start its audio, and the desktop's playback leaves the phone's alone. Every method takes the project's ID; a
project that is not loaded is refused with `-32017`.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `playback/state` | client → host | `RemotePlaybackParams` | `RemotePlaybackState` |
| `playback/play` | client → host | `RemotePlaybackParams` | `RemotePlaybackState` |
| `playback/pause` | client → host | `RemotePlaybackParams` | `RemotePlaybackState` |
| `playback/seek` | client → host | `RemotePlaybackSeekParams` | `RemotePlaybackState` |
| `playback/step` | client → host | `RemotePlaybackStepParams` | `RemotePlaybackState` |
| `playback/setResolution` | client → host | `RemotePlaybackResolutionParams` | `RemotePlaybackState` |
| `playback/changed` | host → client notification | `RemotePlaybackState` | |
| `preview/offer` | client → host | `RemotePreviewOfferParams` | none |
| `preview/candidate` | client → host | `RemotePreviewCandidateParams` | none |
| `preview/signal` | host → client notification | `RemotePreviewSignal` | |
| `preview/setQuality` | client → host | `RemotePreviewQualityParams` | none |
| `preview/close` | client → host | `RemotePlaybackParams` | none |

- **Playhead:** positions are seconds from the scene's start. A playback starts paused at the start of the scene the
  project opens with; `scene` in `RemotePlaybackParams` switches to another scene of `projects/open` and starts it
  from the beginning. Seeking and stepping land on frames; playing past the last frame pauses there, and playing from
  the last frame starts again from the first. `playback/changed` follows every change, with the position when the host
  sent it: while `isPlaying`, the phone moves it on by itself.
- **Resolution:** `full`, `half` or `quarter` of the scene's size (`resolutions` lists the sizes). The stream scales
  the picture down further when its quality needs it.
- **Stream:** `preview/offer` starts the project's stream, or replaces its peer connection. The phone creates the
  offer as the Beutl Web viewer does: receive-only VP8 video (VP9 profile 2 with `hdr`), Opus audio, and the
  negotiated DataChannels `beutl-playback` (ID 0) and `beutl-control` (ID 1). The answer, the host's candidates and
  its connection states arrive as `preview/signal`, tagged with the offer's `connectionId`; send the phone's
  candidates with `preview/candidate`. The host uses the ICE servers the offer lists: on the same network none are
  needed, and STUN finds most other paths. For the rest, `POST /api/v3/remote/ice-servers` of Beutl Web gives a signed-in
  device TURN credentials for some hours. With `relayOnly` the host keeps to the relayed settings, as it does for a
  TURN viewer of the Mobile Preview tab. Frames are rendered only while a stream is open; the phone's stream carries
  its video and, unless its quality is `background`, the scene's audio composed for the phone's own playhead. Pausing,
  seeking and playing again start the audio at the phone's playhead instead of the desktop's. The RTP timestamps of both
  tracks count from the same second, and say when the playhead is at a picture or a sound, so what has the same time
  belongs together.
  `preview/close` ends the stream and keeps the playhead. When the host cannot encode, `preview/signal` says so with
  `encoding-failed`, and names the software that it lacks for that, such as `ffmpeg`, in `component`.
- **Quality:** `preview/setQuality` chooses between three. A switch takes effect at the next frame, from a key frame,
  and the audio plays on through one between `full` and `reduced`.
  - `full` while the preview is shown: 30 frames a second up to 1920 pixels on the longer side at 8 Mbps (VP8) or 12
    Mbps (VP9 HDR) on a direct path, and 15 frames up to 1280 pixels at 2 or 4 Mbps through a TURN relay.
  - `reduced` to show the preview with less data, such as on a mobile network: the settings of a TURN relay on any
    path. It needs the `playback.reduced` capability; an older desktop refuses it.
  - `background` while the picture is only a blurred backdrop, such as behind the agent screen: 4 frames a second up to
    640 pixels at 250 or 400 kbps, without audio.

  Each phone's stream has its own encoder, so its quality changes nothing for other viewers, such as those of the
  Mobile Preview tab.
- **Lifetime:** a playback ends when the phone closes the project (`projects/close`), when its session ends, or
  when the project is no longer loaded on the host.

Beutl on another computer plays a project of the host the same way (`OtherProjectPlayer`), in the preview that it shows
of [the project](#using-a-project-of-another-computer). It shows and plays what
arrives a quarter of a second later, so that a packet can be asked for again, and moves its playhead with the picture
that it shows. When its user pauses, it therefore seeks back to that picture.

### Timeline (`timeline`)

A read-only overview of a scene's timeline for the phone's preview screen: its tracks (layers) and their elements. The
playhead is not part of it; `playback/changed` carries the phone's own.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `timeline/subscribe` | client → host | `RemoteTimelineParams` | `RemoteTimelineOverview` |
| `timeline/unsubscribe` | client → host | `RemoteTimelineParams` | none |
| `timeline/changed` | host → client notification | `RemoteTimelineOverview` | |

- **Scene:** `scene` names a scene of `projects/open`. Without it the host takes the scene the phone plays
  (`playback/*`), or else the one the project opens with. A phone watches one scene of a project at a time:
  subscribing again with another scene switches to it. A project that is not loaded is refused with `-32017`.
- **Content:** the scene's length and frame rate, how many elements it has, and the tracks that have elements, by index
  (0 is the desktop's top row), each with its name and its elements by start time. An element has its ID, name, start and
  length in seconds from the scene's start, kind (`video`, `audio`, `image`, `text`, `shape`, `group`, `scene` or
  `other`), color and whether it is enabled. `format` has the size of the scene's picture, and the sample rate and the
  speakers of its sound. An earlier Beutl leaves it out.
- **Size:** an overview fits in one message. On a scene too large for that, the host keeps the elements that start first,
  and sets `isTruncated`; `elementCount` still counts them all. Names are cut at 200 characters.
- **Changes:** after `timeline/subscribe`, `timeline/changed` carries the whole overview whenever it changes, by the
  desktop's user or by an agent, so the phone never polls. Edits are not counted one by one: the host reads the
  scene again at most every 250 ms while edits go on, and sends only when the overview differs from the last one.
- **Lifetime:** a subscription ends with `timeline/unsubscribe`, when the phone closes the project
  (`projects/close`), when its session ends, or when the project is no longer loaded on the host.

### Using a project of another computer

Beutl on another computer shows a project of the host with the methods above, as the phone does: `projects/open` loads
it, `projects/list` makes the host tell of changes, `timeline/subscribe` shows the timeline, and `threads/*` the agents.
A linked computer also negotiates `threads.background`, so it gets the background work and prediction events of a
thread and can stop one background command with `threads/stopBackgroundTask`.
The paths in an event name files of the host. A client opens none of them, as the same path can be something else there.
The host exports a scene of the project itself ([`computers.exports.scenes`](#a-scene-of-the-host-computersexportsscenes)),
and the client receives the file.

### Linking computers (`computers`, `computers.link`)

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `computers/link` | client → host | `RemoteComputerLinkParams` | none |
| `computers/unlink` | client → host | none | none |

- **Capabilities:** `computers.link` stands for `computers/link`, and every computer gets it. `computers` stands for
  `computers/unlink`, and only a linked computer gets it. A client that lists both sees from the answer whether the
  host still is linked with it. A phone cannot use either.
- **Asking:** the host answers `computers/link` once its user has, however long that takes. It asks even when it is
  still linked with the client, which has lost the link then. `-32020` says that the user refused; the client may ask
  again. `$/cancelRequest` takes the question back, and so does the end of the session. A second question of the same
  computer takes the place of the first.
- **Confirming:** the answer does not make the link on the client yet, whose user compares the code as well. The client
  keeps the session until then, and the host shows the code for as long. When the host ends the session first, the code
  is on one screen only, so the client's user cannot confirm it any more.
- **Ending:** `computers/unlink` ends the link on the host, and with it every session of the client, this one
  included. The client connects once more to see that the host does not offer `computers` any longer.

### Contents of files (`contents`)

Linked computers send each other the contents of files, such as the media of a project. Contents are known by their SHA-256
and their size (`RemoteContent`) and not by a name: what the other computer has already is not sent, and what has arrived
in part goes on where it stopped. Only a linked computer gets the capability `contents`.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `contents/check` | client → host | `RemoteContentList` | `RemoteContentNeeds` |
| `contents/connect` | client → host | `RemoteContentConnectParams` | `RemoteContentConnectResult` |
| `contents/receive` | client → host | `RemoteContentReceiveParams` | none |

- **Sending to the host:** `contents/check` tells what the host does not have. The client opens a direct connection, and
  `contents/receive` has the host get these contents from it there. The host answers once it has all of them and has checked
  their hashes. It keeps them in `~/.beutl/cache/remote-contents/` for the next time, and deletes there what nobody has
  asked about for 30 days.
- **Getting from the host:** the client asks for them on the direct connection. The host only gives what it offers to this
  client, such as the result of something that the client had it do.
- **When something is missing:** `-32021` names the contents that changed or were deleted while they were being sent; the
  others have arrived. `-32022` says how much room there is. After `-32023` the client connects again and repeats
  `contents/receive`, which goes on where it stopped.
- **At most 1000 contents** go into one message.

#### Direct connection

The contents never pass Beutl Web, and no relay either. They travel directly between the two computers: on a TCP connection
within one network or a VPN, and otherwise on a WebRTC data channel. Without either the client gets `-32023`, or finds out by
itself, and tells its user.

The two agree on it with `contents/connect`. Either the client listens and names its IP addresses and its port, or it leaves
them out and the host answers with its own. The other one tries all of them at once. The answer also has an `id` (16 random
bytes) and a `secret` (32 random bytes), both new each time and known to nobody else, as the session is encrypted. When the
connection does not come about within 4 seconds, the client asks again for the opposite direction, and then for a data channel.

Windows asks its user before it lets anybody in, and macOS before a program connects to another computer in the network. So
a host on a Mac listens first, and so does any host that is not on Windows when the client is; otherwise the client does. If
there is a question at all, it comes up on the client, where the user is.

For a data channel the client names no addresses but an `offer`, and the host answers with an `answer`. Both are SDP with all
candidates of the computer in it, so that nothing follows them. Each computer asks a STUN server how it looks from outside, and
waits for the answer for at most 2 seconds. There is one channel, reliable and ordered, which both create with the ID 0
(`negotiated`). The two are given 8 seconds to find each other. The client is the dialer below. It remembers which way worked, and
tries that one first until one of the two computers is in another network, or for ten minutes with a data channel, which is
slower than TCP.

```text
dialer   -> "beutl-contents/1" (16 bytes), id (16), nonce (16 random bytes)
listener -> nonce (16 random bytes)
keys      = HKDF-SHA256(ikm = secret, salt = id || dialer's nonce || listener's nonce,
                        info = "beutl-remote/1 contents", length = 64)
clientToHost = keys[0..32], hostToClient = keys[32..64]
record    = length of the rest (4 bytes, big-endian) || AES-256-GCM ciphertext || tag (16 bytes)
```

The nonce of a record is four zero bytes and then its number in that direction, from 0, as a big-endian 64-bit integer. A
record that does not open ends the connection. Its plaintext is at most 256 KiB after the first byte, which is its type:

| Type | Payload |
|---|---|
| 1 ready | None. The host sends it first on every connection that comes about. The client answers it on one of them, which is the one that both use; the others are closed. |
| 2 get | The SHA-256 of contents (32 bytes), how many of their bytes the sender of this record has (8, big-endian), and their size (8, big-endian). |
| 3 data | The next bytes of the oldest contents that were asked for and have not ended. |
| 4 missing | These contents end here: the other computer does not offer them, or their size is another one. |

Either computer may ask for contents, and may have asked for 64 that have not ended yet. The answers come in the same order.
The connection belongs to the session and ends with it, and a new one takes the place of the one before. It outlives a
session's transport, so a relay that drops does not disturb it.

### Exports for another computer (`computers.exports`)

A linked computer has the host export a scene for it. It sends the project and every file that the export reads as contents
(`contents`), so the host needs nothing more of it and goes on by itself. Only a linked computer gets the capability.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `computers/exports/check` | client → host | `RemoteComputerExportNeeds` | `RemoteComputerExportProblems` |
| `computers/exports/install` | client → host | `RemoteComputerExportInstallParams` | `RemoteComputerExportInstallResult` |
| `computers/exports/start` | client → host | `RemoteComputerExportStartParams` | `RemoteComputerExport` |
| `computers/exports/status` | client → host | `RemoteComputerExportParams` | `RemoteComputerExport` |
| `computers/exports/remove` | client → host | `RemoteComputerExportParams` | none |
| `computers/exports/changed` | host → client notification | `RemoteComputerExport` | |

- **Checking:** `computers/exports/check` tells before anything is sent what keeps the host from making the export: a project
  that needs a newer Beutl, types of an extension that it does not have, a format that it cannot write, or FFmpeg when only
  that would do.
- **Installing what is missing:** `computers/exports/install` has the host install FFmpeg, or an extension whose package the
  client has sent as contents, so that both have the same version. The user asks for it on the client, and nobody is asked on
  the host, whose Beutl shows it like any other installation. It takes as long as the download does, and goes on when the
  client leaves. The host keeps another version of the extension that it already has, and the result names it. Where Beutl was
  started without extensions, or is too old for this one, the result says so.
- **The job:** a `RemoteComputerExportJob` names the project file, the scene, the other files with their contents and what is
  written. The client sends it as contents too. In the project, `beutl-media:export/` and a path stand for a file of the job.
  The project tells nothing about where the files are on the client. The fonts that are installed on the client are in
  `resources/fonts/installed/`, apart from those of the project, as the fonts that Beutl brings along go before them.
- **Text looks the same:** every system reads the families and the weights of a font in its own way. What is the regular
  weight of a family on a Mac can be a light one on Windows. So the job names each face as the client does, by its PostScript
  name, and the default font of the client with the ones that stand in for characters that a font lacks.
- **Starting:** the client chooses the ID of the export. `-32021` names contents that the host does not have. The same request
  again changes nothing, so the client can repeat it when the answer was lost. After an export has failed or was stopped, or
  with another job, it starts a new one.
- **Running:** the host makes one export at a time, in the order they were asked for, whether the client stays or not. Its user
  sees them where Beutl lists its exports, and can stop them. `computers/exports/changed` goes to the client when the state
  changes, and about twice a second with the progress.
- **The encoder:** the host uses the one of the client with all its settings. Without it, as on another system, it takes one of
  its own that writes the same format, size, rates and codecs.
- **The loudness:** with `loudness` in the job, the host measures the mix first and gives it that loudness, with no peak above
  `peakLimit`. Hosts before 2.0.0-preview.26 take no notice of it and do not say `setsLoudness` in their answer to
  `computers/exports/check`, so the client does not have them make such an export.
- **Nothing goes missing unnoticed:** the export fails when the host cannot read an object of the project or open a media file,
  unless the client cannot either and says so in the job.
- **Receiving:** a `completed` export names the contents of a `RemoteComputerExportResults`, which lists its files, and says how loud
  the sound came out when the job has a `loudness`. The client gets them on the direct connection, and those of the files. The
  host keeps them for 24 hours, also when it is started again, or until `computers/exports/remove`.
- **The end of the link** stops the exports of that client and deletes them. No `computers/exports/changed` tells it so. While
  its session is still open, `computers/exports/start` and `computers/exports/status` answer requests that come after the end
  of the link with `-32004`.
- **On the client,** Beutl keeps a record of every export that the host has (`state/remote-control/sent-exports/`). The next
  start goes on with it, even when the project is not open. A host that is away is waited for, and one that the client cannot
  reach directly any more is tried again. Several files are written only under the name that the job asks for with a number, as
  `clip_0001.png`, since they replace what is there.
- **Staying awake:** neither computer goes to sleep by itself while the export runs or a direct connection is open.

#### A scene of the host (`computers.exports.scenes`)

The host also exports a scene of a project that it has itself, and nothing is sent to it first.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `computers/exports/startScene` | client → host | `RemoteComputerExportSceneParams` | `RemoteComputerExport` |

- **Checking:** `computers/exports/check` with a `scene` looks for the media of that scene on the host, and for whether they need
  FFmpeg. The client leaves the types and the endings of the files empty. A file that is not there is told by its name alone.
- **The scene:** `scene` names a project of `projects/list`, a scene of `projects/open` and, unless all of it is exported, a part
  in seconds from the scene's start. The project need not be open, neither for the client nor on the host.
- **Which edits are in it:** the host takes the scene as it is when the request comes, with what its user has not saved. Edits that
  come later do not reach the export, however long it waits for its turn. The media are read where they are, and the export fails
  when one of them is missing, or when no decoder opens a video or a sound.
- **Starting again:** the same `request` again changes nothing, also when the scene has changed since, so the client can repeat it when
  the answer was lost. With another `request` for the same `id`, as when the user asks once more after the video did not arrive, the
  host gives what it has as long as the scene, the files that it reads and the settings are the same. Otherwise, and after an export
  that has failed or was stopped, it exports the scene as it is by then.
- **Everything else** is as for a project that the client has sent: the queue, the encoder, the state that is told, and how the
  client gets the files.

### Projects on several computers (`computers.projects`)

Two linked computers can keep a project the same. Each of them has a copy with files of its own and can work on it without the
other one. The user chooses once which project goes to which computer; from then on both tell each other what is new, and each
one gets what it lacks by itself. Only a linked computer gets the capability.

| Method | Direction | Parameters | Result |
|---|---|---|---|
| `computers/projects/exchange` | client → host | `RemoteComputerProjectNews` | `RemoteComputerProjectNews` |
| `computers/projects/send` | client → host | `RemoteComputerProjectState` | none |
| `computers/projects/join` | client → host | `RemoteComputerProjectJoinParams` | `RemoteComputerProjectState` |
| `computers/projects/get` | client → host | `RemoteComputerProjectGetParams` | `RemoteComputerProjectOffer` |
| `computers/projects/leave` | client → host | `RemoteComputerProjectParams` | none |

- **Beginning:** `computers/projects/send` gives a project of the client to the host, which makes a copy, or takes its own
  project with the same ID for the copy. `computers/projects/join` is the other way round, for a project that the client has
  found with `projects/list`. Until the host has answered `computers/projects/send`, the client tells it nothing about the
  project in `computers/projects/exchange`, as the host would not know it yet and say so in `left`.
- **Which copy has more:** a state (`RemoteComputerProjectState`) counts the changes of every copy that are in it, by the
  copy's ID. A copy has something new for another one when one of its numbers is higher. When that goes both ways, both have
  changed something. Two states with the same `contents` are the same project whatever their numbers are, and both then take
  the higher ones.
- **Telling:** a computer calls `computers/projects/exchange` when it gets online, once the user has closed a project that has
  been changed, and before it opens one. Both learn how the copies are. Nothing is sent with it.
- **Getting:** a computer that lacks something calls `computers/projects/get`. The host reads its copy as it is now and
  offers a `RemoteComputerProjectVersion` with every file of it (see [Contents of files](#contents-of-files-contents)), until
  it is asked again. With it come the versions and the threads that the client does not have. The documents come first, so
  that the project can be opened, and then the files that are not on the client yet, the small ones before the large ones. A
  computer tells in `missing` how much it still lacks, and in `problem` why it does not get on, since whoever has sent the
  project is at the other one. It tries again after a while, and at once when a user of the other computer asks for it
  (`isAsked`).
- **Taking in:** Beutl writes a version into the folder only while no window has the project, and all documents or none. It
  keeps the version before for as long as the next one, so that the user can go back.
- **Transcripts:** what is said in the media, with the words that a user has corrected, is a document for each media file
  (`transcripts/*.transcript.json`). A computer never deletes one because a version lacks it: an earlier version of Beutl does
  not send them.
- **Both have changed something:** nothing happens until the user chooses one version on either computer. The chosen one gets
  a higher number than both, so it is news for everyone. It names what it took the place of in `replaced`, and a computer that
  has such a version keeps it, in the history of the project or as another project, before it takes in the chosen one.
- **Version history:** the computers have the same Git history. The client names the commits that its branches end with, and
  the host gives a Git bundle with those that came after them. Where both have made versions in a branch, the client makes a
  merge commit. It is the same one on both computers, except when a user has chosen between two versions: that one says which
  was chosen (`Beutl-Snapshot: sync <commit>`). So every version of either computer stays, and can be brought back on both.
  When the project has gone on in another branch there, the client follows, and each branch keeps its own versions. Git does
  not write the files of the project, which come as they are on the host; it only writes those that are no part of the
  project, such as a text file next to it. The media that earlier versions have in Git LFS come as contents, after everything
  else.
- **What of a history is not sent:** tags, remotes and their settings. A history stays where it is, and the project goes
  without it, when its repository has more than the project in it, lacks older commits, is in the middle of a merge, or has
  links in it. The same goes for media in Git LFS and a client that has no Git LFS. When the host only cannot read the
  history at the moment, the `state` of its answer has no `commit`, and the client asks for it again another time.
- **What the history says of files elsewhere:** its documents have the names that the first computer had for them (`reference`
  of a source). The others know in `.git/beutl/shared-files.json` where theirs are, so that nothing looks changed.
  `.git/beutl/shared-computers.json` has the names of the computers that made the versions. Neither is in a commit, as a commit
  can go to a server.
- **Threads:** the transcripts of the agents' threads go along with the project, and nobody has to choose between two of
  them. Every thread counts its changes by itself, and says which copy has changed it last (`owner`). Where both computers
  have gone on with a conversation, there are two threads on both from then on: the one that began it keeps the thread, and
  what was said on the other one is in a new thread with the name of that computer in its title. A deleted thread goes
  everywhere, unless somebody has gone on with it. The session of an agent does not leave its computer, and neither does what
  the agent may do without asking. When the user goes on with a thread on another one, a new session begins there, with the
  messages so far, after a `threadMoved` event.
- **Files in messages:** pictures and pasted texts come with the thread. A message names them by their contents, and a file
  of the project by its place in the folder. Any other file stays on its computer, and the message says where it was
  (`beutl-sync:elsewhere/`). A project can be on more than two computers, so a computer names a file that is still on its
  way to it by its contents, too, and offers it once it has it. A computer that does not get such a file keeps it, and
  asks for it again once the other one tells another `messageFilesStamp`, which it does when it has got files. A computer
  that has forgotten a file that it did not get, as after the two stopped sharing and began again, names it by the place
  that it chose for it, whose last part comes from its contents. A computer that has the file in that conversation, or
  still expects it there, takes that name for its own.
- **Documents** go as text and are the same files on both computers, except for files that are not in the folder of the
  project. Those have an ID that is the same everywhere (`beutl-sync:` in a document), and each computer knows where it keeps
  them. A computer that does not have such a file puts it into `resources/` in the folder of the project. It never writes over a
  file elsewhere.
- **What a computer does not send:** files that only a document or a message from another computer names, and which happen to
  be here; and what Beutl keeps for one computer (`.beutl/`). Files in a shared media folder only go to a computer that has
  none under the name, and not at all when the project knows a repository for the folder.
- **Ending:** `computers/projects/leave`, or the end of the link between the two. Both go on with what they have. A host that
  does not know the project any more says so in `left`.
- **On each computer,** Beutl keeps what it knows of a project in `state/remote-control/projects/`, and what the other computers
  list, for as long as they are away, in `state/remote-control/projects-elsewhere/`.

## Changing the protocol

- **A new method, notification or optional member:** add it behind a new capability. No version change.
- **A change an older peer would misread:** raise `RemoteProtocol.ProtocolVersion`. Raise `MinimumProtocolVersion` only
  when the desktop drops the old behaviour.
- **A change to frames, the key exchange or session messages:** raise `RemoteProtocol.WireVersion`. Peers on different
  wire versions cannot talk at all, so avoid it.

After changing a message type, regenerate the schema and commit it with the change:

```sh
BEUTL_UPDATE_REMOTE_SCHEMA=1 dotnet test tests/Beutl.RemoteControl.Tests --filter "FullyQualifiedName~RemoteProtocolSchemaTests"
```
