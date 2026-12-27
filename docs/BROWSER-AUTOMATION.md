# Browser launcher and Playwright

ClientLab has one game server, the C# game host (`desktop/ClientLab.Launcher/Services/GameHost.cs`). The desktop
window, the browser launcher and the headless `--serve` mode below all run it; there is no separate Python server.

## Headless game server (`--serve`)

`--serve` starts only the game host, without a launcher window, so Playwright or a normal browser can open the game:

```powershell
# The game the launcher last prepared (its data folder's active.json), NosCore code minted per page load:
dotnet run --project desktop/ClientLab.Launcher -- --serve --user <account> --password <password>
# A dev build from recomp/wasm/compile_all.py against your own install:
dotnet run --project desktop/ClientLab.Launcher -- --serve --game "C:\Program Files (x86)\Nostale" `
    --build C:\tools\re\work\wasm\web --user <account> --password <password> --source-root .
# Published executable:
./ClientLab.exe --serve --user <account> --password <password>
```

It prints one machine-readable line, `CLIENTLAB_URL=http://127.0.0.1:8077/`, and serves until Ctrl+C. Point
`drive.mjs`, `iterate.py` or Playwright's `page.goto` at that URL; a top-level navigation passes the host's
Host/Sec-Fetch-Site/Origin checks, while other sites' requests are refused.

| Option | Meaning |
|---|---|
| `--game <dir>` / `--build <dir>` | Game folder and browser build (`nostale.js`). Without `--game`, the prepared game in the data folder is used. `--build` defaults to `$NOSRECOMP_WORK/wasm/web`. |
| `--client-exe <file>` | The exact executable the build was recompiled from, mounted as `NosCore.exe`. Defaults to the game folder's `NosCore.exe`, then `NostaleClientX.exe`. |
| `--port <n>` | Loopback port, default 8077; 0 picks a free one. |
| `--user <name> --password <pw>` | NosCore account: a fresh launch code is minted from `--auth-url` (default `http://127.0.0.1:8080`, where a local NosCore web API listens) on every page load. A failed sign-in is printed on the console with its reason. |
| `--auth-code <code>` | A pre-issued code instead (or `CLIENTLAB_AUTH_CODE`). |
| `--provider noscore\|gameforge` | Defaults to `noscore` with `--user`/`--auth-code`, otherwise `gameforge`: open the URL with `?login=gameforge` to sign in from the page. |
| `--host <host>`, `--remap FROM=TO` | NosCore only: send every connection to this host, or a port elsewhere (repeatable). The host defaults to the `--auth-url` host, so the client never reaches the official login server it has built in. |
| `--gf-installation-id`, `--gf-identity-file`, `--gf-user-agent` | Gameforge identity overrides (or `TNT_INSTALLATION_ID`, `GF_IDENTITY_FILE`, `GF_USER_AGENT`); otherwise the launcher's saved settings and the Windows registry. |
| `--packet-log` | Write the packet log, as the launcher's packet logger does. |
| `--open` | Also open the URL in the default browser. |
| `--data-dir <dir>`, `--source-root <dir>` | Launcher data folder (settings, prepared game, saved game options); page sources from a checkout instead of the executable. |

Game options the page saves (Config.ini) go to the data folder, as in the desktop window. On Windows the executable
attaches to the terminal that started it, so its output shows there.

## Preparing a game without the window (`--prepare`)

`--prepare` runs the launcher's Prepare step from a terminal: it brings the data folder's game to the current official
client (files `--game` already has are copied instead of downloaded), recompiles it from the committed
`symbols/<md5>/` with the seeds the launcher derives itself, compiles the runtime, and makes it the data folder's
active build. It prints `CLIENTLAB_RUNTIME=<folder>` and `CLIENTLAB_GAME=<folder>` when done, and exits non-zero with
the reason otherwise. A second run with an unchanged client reuses the build and returns at once.

```bash
ClientLab --prepare --data-dir ~/clientlab-data [--game <existing install>] [--emcc <path to emcc>]
ClientLab --serve --data-dir ~/clientlab-data --user <account> --password <password> --port 8090
```

`--emcc` uses that Emscripten instead of letting the launcher fetch its own tools, which a machine behind a proxy may
not reach. On a fresh Linux machine, the whole route from nothing to a served client is:

```bash
git clone --depth 1 https://github.com/emscripten-core/emsdk.git && emsdk/emsdk install latest && emsdk/emsdk activate latest
dotnet build desktop/ClientLab.Launcher -c Release
dotnet desktop/ClientLab.Launcher/bin/Release/net10.0/ClientLab.dll --prepare --data-dir ~/clientlab-data \
    --emcc "$PWD/emsdk/upstream/emscripten/emcc"
```

With `--user`, the client plays on the `--auth-url` host (127.0.0.1 by default); `--host` sends it somewhere else.

## Browser launcher

The browser launcher uses the desktop launcher's C# coordinator, authentication state
machine, credential vault, update preparation, recompiler, and game host.

```powershell
dotnet run --project desktop/ClientLab.Launcher -- --browser --no-open --port 8077
# Published executable:
./ClientLab.exe --browser --no-open --port 8077
```

Open the URL printed at startup, including its fragment on the first visit. The fragment
is the local API capability; the page retains it in session storage and removes it from
the address bar. `--no-prepare` skips startup preparation for isolated UI tests.
Both the desktop launcher and browser offer **Gameforge** and **Private server** modes.
Private server settings include the game folder, NosCore authentication URL, an optional
game host override, and optional `originalPort=serverPort` mappings.

## Explicit CAPTCHA and MFA answers

An image challenge shows the official instruction, four numbered items, and the target.
The user can drag an item, click its numbered button, or provide its number. When the
user says "the answer is 4", an automation agent can submit that answer:

```javascript
await page.getByLabel('Matching item number', { exact: true }).fill('4');
await page.getByRole('button', { name: 'Submit CAPTCHA answer', exact: true }).click();
// Alternatively:
await page.getByRole('button', { name: 'CAPTCHA answer 4', exact: true }).click();
```

Use the displayed challenge. Its version travels with the answer; stale answers are
rejected. Wait for the next stage rather than assuming that submission succeeded.
An automation agent should pause for an explicit user answer when an image challenge
appears. The UI does not implement an image-solving service.

For MFA, enter the code supplied by the user in `getByLabel('Authenticator code')`, then
click **Verify code**. Gameforge proof-of-work runs through its official hosted widget;
it does not require an image answer. Device collection uses a visible, full-size browser
frame and the actual browser's identity data.

## Shared local API

Requests use `X-ClientLab-Token` with the capability from the startup URL. The server binds
to loopback, validates Host/Origin, and does not expose credentials in state or Activity.
Saved credentials are restored through the OS vault, never browser local storage.

| Endpoint | Purpose |
|---|---|
| `GET /api/state` | Preparation, settings, Activity, sign-in stage and current challenge |
| `GET /api/news` | Complete official news/event feed |
| `POST /api/settings` | Save mode, game folder and server settings |
| `POST /api/task` | Start `startup`, `check`, `prepare`, or `tools` |
| `POST /api/cancel` | Cancel preparation |
| `POST /api/signin` | Start credentials sign-in |
| `POST /api/challenge` | Submit an explicit OTP or one-based CAPTCHA answer and version |
| `POST /api/account` | Select a linked game account |
| `POST /api/play` | Obtain a fresh launch code and open the prepared runtime |
| `POST /api/close-game` | Close the game's local host and socket connections |
| `POST /api/signout` | End sign-in and remove this mode's saved credentials |

## Analysis is a development step

Run Ghidra for each supported executable version, not on players' machines:

```powershell
./tools/analyze-client.ps1 -ClientExe /path/to/NostaleClientX.exe -WorkDir /path/to/local-analysis -GhidraDir /path/to/ghidra
```

The script exports Borland Delphi function ranges, VMT/dynamic-method boundaries, and
supplemental default-analysis entry points into `symbols/<exact-md5>/`. Review and test
that metadata, then commit it and bundle it with ClientLab. Proprietary executables,
Ghidra databases and generated client C remain in the local work directory.

The launcher performs patching and recompilation in C# using the matching map. Asset
patches reuse the compiled runtime. An unknown executable requires a compatibility
update; it never silently reuses a different executable's map or replaces a good build
with an incomplete analysis.

## Driving the game through its own functions

`recomp/web/control.js` lets a test or an agent play without aiming the mouse. The page sends one JSON request at a
time through a shared buffer (`window.clientControl.request({...})`); the game thread answers it between window
messages, so a client function called there runs where the client's own input handlers would. Nothing builds or
sends a packet: an action is the call a click or a key ends in, and the client sends what it would have sent for it.

The functions and globals are found by byte patterns in the client's code, so they follow the executable rather than
a fixed address. `{op: 'api'}` lists what this build resolved (0 = not found).

| Request | What it does |
|---|---|
| `{op:'state', radius, vnums, kinds}` | Character (id, name, map, cell, level, HP/MP, sitting), target, monsters, NPCs, players, ground items, nearest first with their `distance`; the optional filters keep entities within `radius` cells, with those `vnums`, or only some lists |
| `{op:'skills'}`, `{op:'inventory'}`, `{op:'grid'}` | Learned skills, inventory, the map's walkability grid |
| `{op:'walk', x, y}` | A floor click on that cell: the character walks there and the mates in control are ordered along |
| `{op:'select', id, kind}` | Selects the entity as the target; `kind` (`monster`, `npc`, `player`) picks the list when a monster and an NPC share the id |
| `{op:'interact', id, kind}` | A click on the entity: select it, walk up, then attack with the armed skill or talk |
| `{op:'skill', castId, target, onSelf}` | Selects the target, arms the skill from the skill bar and uses it; with `onSelf`, arms it and acts on the character itself, as a click on yourself does (a heal); refused while sitting, on cooldown or out of range |
| `{op:'pickup', id}`, `{op:'collect', id}`, `{op:'rest'}` | Picks up, collects from a map object, sits or stands |
| `{op:'use_item', vnum}` or `{op:'use_item', pocket, slot}` | A double click on the inventory item |
| `{op:'dialogs'}` | Open yes/no boxes (revive, teleport offers, confirmations): their text and what Yes and No answer |
| `{op:'info_boxes'}`, `{op:'info_confirm', text, index}` | Open info boxes (a message such as "Enter the price." with one Confirm button), and a press on Confirm of the one whose text contains `text` (or the one at `index`) |
| `{op:'answer', yes, text, index}` | Presses the Yes or No button of the box whose text or answers contain `text` (or the one at `index`) |
| `{op:'npc_dialog'}`, `{op:'talk_choose', index, text}`, `{op:'close_npc_dialog'}` | Whether the NPC talk window is open with its lines and the command each sends, a click on one line, and ending the talk by clicking its last line (End Dialogue), which sends what the server waits for, such as the `n_run` that spawns a time-space room (`interact` and `draw_item` end a leftover talk first) |
| `{op:'offer'}`, `{op:'answer_offer', accept}` | The offer window a talk line such as Get Quest opens instead of sending its command, and its buttons: accept sends the command, otherwise back to the talk |
| `{op:'reward_window'}`, `{op:'draw_item'}` | Whether the reward window (time-space score, raid box) is open and drawn, and its Draw Item button (closes a talk window first, which would swallow the click) |
| `{op:'bazaar_window'}`, `{op:'bazaar_search', name, page}` | Whether the NosBazaar window is open, and a search: the name goes into its Name field, then page 0 presses Search and a later page does what the page arrows do; the client builds and sends `c_blist` |
| `{op:'bazaar_list', pocket, slot, amount, price}` | Lists an inventory item: opens the List tab and the item's pocket, drops the item on the List tab's slot, enters the amount in the box a stack opens, types the price per unit and presses List; the client checks them and sends `c_reg` |
| `{op:'shop'}` | The open item shop, Academy training tab (skill shop) or Academy class skills tab (Skill Academy): which one, and every entry with its slot, vnum and name (and for a skill whether the client lets the character learn it), read through every row of the scroll bar; the Skill Academy's plus skills are read by selecting each basic skill, and list the basic skill they upgrade |
| `{op:'shop_buy', slot, amount}` | A click on the item shop slot, then the amount typed into the box it opens and its OK pressed; the client sends `buy` |
| `{op:'shop_learn', vnum}` | A click on the Academy skill (training or class skill; a plus skill after a click on its basic skill), which opens the client's learn confirmation; answer it with `answer` and the client plays its learning bar before sending `buy` |
| `{op:'mates'}` | The mates the client drives: entity info plus their current order, stance and whether they are in control |
| `{op:'pet_select', pet}` | A click on one of the player's own mates, which puts it in control |
| `{op:'pet_attack', target, pet}` | A click on a monster with the mates in control: each mate (or only `pet`, clicked on first) attacks it until it dies or gets a new order |
| `{op:'pet_move', x, y, pet}` | A floor click with the mates in control: each mate (or only `pet`, clicked on first) walks to the cell |
| `{op:'read', address, length}`, `{op:'scan', signature}`, `{op:'call', address, eax, edx, ecx, stack}` | For finding new structures and functions |

`recomp/web/mcp.mjs` wraps these, plus screenshots, clicks and keys for the windows that have no call yet, as an MCP
server over stdio. It opens its own Chromium on the game host:

```bash
claude mcp add clientlab -- node /path/to/NosCore.ClientLab/recomp/web/mcp.mjs --url http://127.0.0.1:8090/ --params PORT_SCREEN=1280x720
```

### From shell scripts

A script that has no MCP client runs the same tools as steps: a JSON array of `[tool, args]` pairs (or
`{ "tool": ..., "args": ... }`), plus `["sleep", { "ms": 1500 }]`. Each step prints one line with its result and time,
images are left out (pass `save` to `screenshot`), and the run stops at the first failed step with a non-zero exit.
`--steps @file.json` reads them from a file.

```bash
# One run: opens the browser, runs the steps, closes it.
node recomp/web/mcp.mjs --params PORT_SCREEN=1280x720 --steps '[["enter_world"],["screenshot",{"save":"shots/world.png"}]]'
# Keep one browser across many shell commands: start the MCP with an HTTP port (loopback only)...
nohup node recomp/web/mcp.mjs --params PORT_SCREEN=1280x720 --http 9300 </dev/null >mcp.log 2>&1 &
# ...then send it steps; the character stays logged in between them.
node recomp/web/mcp.mjs --to http://127.0.0.1:9300 --steps '[["walk",{"x":80,"y":112}],["client_state"]]'
```

The HTTP port takes `POST /steps` with the same array and answers 200, or 422 when a step failed. Its steps and an MCP
client's tool calls run one after another on the same page.

`enter_world` picks the first server and channel and the character slot, and returns once the map is on screen (the
client is in the world about two seconds before it draws anything, so an earlier screenshot is black); the other tools
then work on the character in the world. On another server's character select, pass `slot` (or start the MCP with `--slot x,y`) as the
character's position on a screenshot. `screenshot` returns its size, and `click` and `slot` take that screenshot's
pixel coordinates, whatever the window size. `screenshot` with `save` also writes the PNG to a file, and
`before_after` puts two saved screenshots side by side under captions in one PNG, ready for a pull request.

The launcher serves the web files built into it, extracted under `%LOCALAPPDATA%\NosCore.ClientLab\sources\<hash>`;
a rebuilt launcher extracts a new copy. To try edits to `recomp/web` without rebuilding, start it with
`--source-root <path to this repository>`, then close the game and press Play again: reloading the page alone signs
the character out mid-session.

To drive the desktop app instead, start it with `CLIENTLAB_DEVTOOLS_PORT=9222` and attach to it; `client_close` then
only disconnects and leaves the app running:

```bash
claude mcp add clientlab -- node /path/to/NosCore.ClientLab/recomp/web/mcp.mjs --attach http://127.0.0.1:9222 --log C:/dev/clientlab-actions.jsonl
```

The game reads one key or button change per frame, and a software-rendered client in a container can run at 5 or 6
frames per second, so typed text reaches it seconds after Playwright sends it. `click`, `drag`, `press_key` and
`type_text` return once the game has read all of their input (and say how long that took when it was over a second), so
a screenshot or state read right after them shows the result. `client_state` reports the frames shown per second as `fps`.
`client_memory` reports what the running game holds: its heap and the parts of the game files it keeps in memory.

The client starts in the language of `region` in the page URL (it passes `gf <region>` to the client): 0 English, 1
German, 2 French, 3 Italian, 4 Polish, 5 Spanish, 7 Czech, 8 Turkish (6 is Russian,
which has no data any more). `--prepare` already downloads every language's
data, so `--params "PORT_SCREEN=1280x720&region=2"` gives a French client.

`--log` appends every action (walk, select, answer_dialog, ...) with its arguments and result as one JSON line, so a run
can be replayed or reviewed next to the packet log. Reads such as `client_state` and `screenshot` are left out.

With the packet log on (`PORT_PACKET_LOG=1`, which the MCP adds to the pages it opens, or the launcher's packet logger
setting), the page keeps the last 2000 cleartext packets. `packets` lists them and `wait_for` waits for one by header,
direction or text, counted from just before the last action so a fast reply is not missed. `wait_for` also takes
`dialog` to wait for a yes/no box.

`guard` keeps a character alive while an agent thinks: below `hp_below` or `mp_below` percent it uses `hp_item` or
`mp_item` from the inventory, and it presses Yes on any box whose text or answers contain one of `accept` (a teleport
offer, `#revival^0`). It runs before each tool, inside `walk` and `wait_for`, and every second while the MCP is idle;
With `end_talk_after`, it also ends a talk window left open that many seconds through its End Dialogue line: the client drops one by itself after 30 s without sending the command a time-space room waits for. `guard` with no arguments shows what it did. Its settings are kept in `--guard <file>` (by default next to the `--log`
file) and restored when the MCP restarts. `client_state` lists entities nearest first with their distance in cells,
so an agent can pull the closest group instead of a whole room.

`walk` refuses a cell on or next to a portal of the current map (the client's own portal list, shown by `portals`)
unless `through_portal` is set, so a character is not sent through one by accident. Around portals it plans the route
itself, in legs short enough that no route the client could pick between them passes one, and a `walk` with `wait`
off is refused when it could. With `through_portal`, the route still keeps off every other portal, such as a time-space's exit. A walk that ends on another map returns the character there with `changedMap`; when it arrives on or next to a portal, it is stopped two cells away from every portal, since a walk that ends on one can send it straight back.

`client_state` leaves out monsters the server has reported dead (an `su` whose target is no longer alive, or `die`)
until they appear again, since the client keeps drawing them; this needs the packet log. `use_item` refuses while the
character is dead or a revival box is open, and whenever the client would name another entity than the character as
the item's user.

`interact` and `pick_up` return once the walk to the target is over and, for `pick_up`, once the item has left the ground. `rest` returns once
the server has sat or stood the character, and `use_skill` waits up to `wait` seconds for the skill's cooldown,
selects the target first, and with the packet log on fails unless the client actually sent the cast. A monster whose
`in` carries a dialog id is talked to rather than hit: every click, interact or skill on it sends `npc_req`, so only a
pet can attack it.

`pet_attack` and `pet_move` give the order the way the client's clicks do with the mates in control; the client's own mate AI then walks
the mate, sends `ptctl` for its steps and `suctl` for each hit at the mate's attack speed. A mate whose HP is at 10 %
or less, or that is busy with a stance those clicks leave alone, is skipped and reported. Without an order, the
client sends a mate after a monster only in the defending stance, when that monster hits the character.

The mates in control are the client's own list, not every mate it drives. Outside a Miniland the client puts the team in
it as their `in` arrives; inside one it adds none, so Miniland residents and the team stay put until the player clicks
on a mate (`pet_select`).

The client gives up on a long detour without moving. When a `walk` stalls, the MCP finds a path on the map grid and
walks it in short legs; if that fails too, `walk` returns an error with where the character stopped. The guard's
`food_item` is eaten only when no monster is within `safe_radius` cells, since eating sits the character down.

On a Linux machine without a GPU, headless Chromium stops updating the canvas after the login screen, although the
game keeps running. Run it headed under Xvfb with ANGLE on Mesa's GL instead:

```bash
sudo apt-get install -y xvfb libegl-mesa0 libegl1 libgles2
CHROME_ARGS="--use-angle=gl --ignore-gpu-blocklist" xvfb-run -a -s "-screen 0 1920x1200x24" \
  node recomp/web/mcp.mjs --headed --params PORT_SCREEN=1280x720
```

The control requests do not depend on the display; only `screenshot` does.
