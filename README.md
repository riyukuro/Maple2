# Maple2 for the KMS2 client, build 2525

This is a fork of [Maple2](https://github.com/MS2Community/Maple2), the MapleStory2 server emulator in C#, for the
Korean MapleStory2 client, build 2525. Its branch is `kms2525`. The fork is standalone: it no longer takes upstream
changes, and where an inherited system works differently from the client, it is rewritten from the client. Upstream's
own README text and credit are kept below, under [Upstream](#upstream).

Three clients play on it:

- [MS2Godot](https://github.com/riyukuro/MS2Godot), a new client built on Godot that reads your own KMS2 client data.
  It is the main client today. It also uses the server extensions: the channel load in the server list and the
  HTTPS ticket login (see "Server extensions" in [Fixes so far](FORK.md#fixes-so-far-by-system)).
- The restored client: [MS2Recomp](https://github.com/riyukuro/MS2Recomp), branch
  [`restore`](https://github.com/riyukuro/MS2Recomp/tree/restore), a recompiled KMS2 client with features that the KMS2
  build lacks or cannot reach, such as Mushking Royale (Maple Survival) and the Crimson Tear Mine arena row.
- A stock KR client of build 2525. Set `MS2_SURVIVAL_CLIENT=0` for it: the server then stops sending the survival
  lobby, season and queue state that only the restored client reads. It lacks the restored windows (see
  [Maple Survival](FORK.md#maple-survival-mushking-royale)).

The restored and stock clients get retail packets only; outside Mushking Royale the server treats them the same.

**The last global client (GMS2, version 12) can log in, fight, do quests and dungeons, use its items, meet people, live in a home and shop.**
Tried with our own build of its program only. With `CLIENT_VERSION=12` a server speaks to that client instead of a Korean one: login, characters,
maps, walking, channels, skills, monsters, quests, dungeons, the bag, the bank, enchanting, gems, item boxes and pets work, and so do
chat, friends, parties, guilds, clubs, mail, homes, life skills, shops, the Meret Market, the black market, beauty shops and trades between
players; some windows do not. It is there to try, not to play. See [Trying the global client](#trying-the-global-client).

[FORK.md](FORK.md) is the full record: every change, by system, with the client function it follows.

## Goals

- **Every feature is on by default.** An operator turns a feature off through their own client's
  `table/feature.xml` before the ingest. The servers have no runtime switch for it.
- **Money, items and rewards are checked on the server.** A request that would give mesos, merets, items, exp or a
  reward is checked against the data and the player's state, whatever the client claims.
- **Movement, reach, timing and hits are never stricter than the client.** Where the server cannot know the client's
  state exactly (a death or a stance that has not reached the client yet, lag), it lets the request through.
  A refusal is quiet: no error box that the client would not show itself.
- **The client source is the reference.** Each fix names the client function and file it follows. Upstream and other
  servers are not used as the reference.

## Quick start

### On Windows

1. Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) and
   [MySQL 8](https://dev.mysql.com/downloads/installer/). Remember the password you give MySQL's `root` user.
2. Download this repository (the ZIP is fine: unpack all of it) into a folder of your own, not under Program Files or
   OneDrive, and double-click `setup.bat`. It asks for the MySQL login and for the
   `MapleStory2.exe` of your client, and does the rest: settings, build, data pack, a copy of the client files the
   server needs (5.6 GB, your client is not changed) and the databases. The last part, the navigation meshes of about
   1,900 maps, takes some hours the first time and up to 12 GB of memory.
3. If it stops, the last lines say why. Run `setup.bat` again: it goes on where it stopped and keeps your settings
   and characters.
4. Double-click `start.bat`. It starts World, then Login, Web and Game, each in its own window or tab.
   Ctrl+C in a window stops that server; stop Game before World. With many players online, do not close the Game window
   instead: Windows gives a closed window about five seconds, which may not be enough to save everyone.

### By hand (Linux, or without the script)

You need the .NET 8 SDK, MySQL 8 and the `dotnet-ef` tool of version 7
(`dotnet tool install --global dotnet-ef --version 7.0.20`; the newest one does not run on .NET 8). Then:

1. **Data.** Take the data pack [MapleStory2-XML v1.3.2](https://github.com/MS2Community/MapleStory2-XML/releases/tag/v1.3.2),
   not `releases/latest`. Copy a client's `Data` folder and put the pack's four files (`Server.m2d`, `Server.m2h`,
   `Xml.m2d`, `Xml.m2h`) into the copy. Check them against the sha256 list in
   [Data and ingest](FORK.md#data-and-ingest).
2. **Settings.** Copy `.env.example` to `.env` and set `MS2_DATA_FOLDER` to that copy, the database settings
   (`DB_IP`, `DB_PORT`, `DB_USER`, `DB_PASSWORD`, `DATA_DB_NAME`, `GAME_DB_NAME`) and `LOCALE` to the region of the
   client you play (KR when unset). The ingest and the servers must use the same `LOCALE`. `DATA_DB_NAME` and
   `GAME_DB_NAME` are two databases and need two names. For a Korean client also set `MS2_PLAYED_CLIENT_XML` to the
   `Xml.m2d` of that client.
3. **Ingest.** Run `Maple2.File.Ingest`. It fills the metadata database and runs `dotnet ef database update` in
   `Maple2.Server.World` for the game database. The fields need navmeshes: get the submodule
   (`git submodule update --init`), or run the ingest once with `--run-navmesh` to build them (some hours).
4. **Start** the World server first, then Login, Web and Game (`start.bat` on Windows starts all four).

After you pull an update:

- **Ingest commits.** After a commit that touches `Maple2.File.Ingest` (FORK marks such changes "needs a re-ingest"),
  run the ingest again before the servers start. The servers stop at start when the metadata database is older than they are.
- **Migrations.** A commit that adds a migration needs `dotnet ef database update` in `Maple2.Server.World` (with
  docker compose: `docker compose --profile ingest run --rm file-ingest`). Until then the World server does not start and
  names the missing migrations; see [Database migrations](FORK.md#database-migrations).
- **Servers on several machines.** With `GRPC_BIND_IP` set, or a `GRPC_*_IP` that names another machine, World, Login and Game
  no longer start without a `GRPC_SECRET` of 16 characters or more. `openssl rand -hex 32` makes one; write the same line into the
  `.env` of every machine before you start them. One machine, and `docker compose` as it comes, need nothing.

After you change something in the game's data yourself (a price, an item, an npc, a map), name what you changed, and the
ingest takes only that: `dotnet run -- --only items,npcs` in `Maple2.File.Ingest`. Then restart the servers: they keep the
rows they have read. If you moved what npcs walk on or around (walls, floors), add `--run-navmesh`. More in [Import only what you changed](FORK.md#import-only-what-you-changed).

### It does not start, or I cannot enter

The windows of the servers and of the setup say why. Look for these words:

| Message | What to do |
| --- | --- |
| Ingest: `... is not the data pack's Xml.m2d but a client's own` | The folder of `MS2_DATA_FOLDER` (with docker: `MS2_DOCKER_DATA_FOLDER`) needs all four files of the data pack: `Xml.m2d`, `Xml.m2h`, `Server.m2d` and `Server.m2h`. The client's own `Xml.m2d` (with its `Xml.m2h` beside it) belongs in another folder, and `MS2_PLAYED_CLIENT_XML` names it there. Then run the ingest again. |
| Ingest: `... is not the global client's Xml.m2d` | `CLIENT_VERSION=12` is set and the folder of `MS2_DATA_FOLDER` is a Korean client's. See [Trying the global client](#trying-the-global-client). |
| Ingest: `Another import is writing to the database ...` | Two ingests were started for one database. Wait for the other one to end; this one changed nothing. If no other one runs, its connection is still open on the database: the message has its number, and it goes away by itself. |
| Game: `The metadata database has no maps` (or `no map entities`) | The ingest did not run or did not finish. Run it to its end (`setup.bat`, or `Maple2.File.Ingest`); its last lines say why it stops. The ingest and the servers must use the same `.env`. |
| Game: `There are no navigation meshes in ...`; setup: `there are no navigation meshes in ...` | The folder `Maple2.Server.Game/Navmeshes` is empty, as a ZIP download and a plain `git clone` leave it. With a clone: `git submodule update --init`. With a ZIP: run `setup.bat` without `-NoNavmesh`, or `Maple2.File.Ingest --run-navmesh` (some hours). Then build again (`start.bat` builds; with docker: `docker compose build`). |
| Game: `... maps have no navigation mesh in ...` | The server runs, but the named maps cannot be entered. `Maple2.File.Ingest --missing-navmesh` builds them and leaves the others as they are; then build again. |
| Game: `Entry of character ... refused: no field for Map:...` | The map the character stands on cannot be opened, nor a town: see the three lines above. The player reads "This server cannot open the map of your character". |
| Game: `Entry of account ... refused: ... token` | `expired token`: the client took more than two minutes to reach the Game server. `used token` or `ended token`: an older try of the client, or the account logged in again. `unknown token`: World was started again in between. `token of another account` or `of another machine`: not the client the entry was given to. The player reads in all of these that the entry time has passed, and logs in again. |
| World, Login or Game: `The server does not start: its internal gRPC port would be open to other machines` | Whoever reaches that port controls the whole server. For servers on several machines, write `GRPC_SECRET=` and the output of `openssl rand -hex 32` into `.env`, the same on every machine. When all of them run on one machine, close the port: take `GRPC_BIND_IP` out of `.env` and set `GRPC_WORLD_IP`, `GRPC_LOGIN_IP` and `GRPC_GAME_IP` to `127.0.0.1`. With docker, the message is at the end of `docker compose logs world`; the container tries again, at last once a minute, and starts after `docker compose up -d` with the setting in place. |
| The client finds no server, or loses it after the character select | The servers listen on 127.0.0.1 only; see the next paragraph for other machines. |

The servers listen on loopback (127.0.0.1) only, unlike upstream. To serve other machines, set `MS2_BIND_IP`
(`0.0.0.0` for all interfaces) together with upstream's `GAME_IP` and `LOGIN_IP`. Read
[Running a public server](#running-a-public-server) first. Login listens on port 20001, each Game channel on 20002 plus its channel id, and Web
on 4000 (`WEB_PORT`). With `docker compose`, the servers bind all interfaces inside their containers (so they
reach each other), and `MS2_BIND_IP` in `.env` is the host address their ports are published on, loopback when unset.

### Trying the global client

One server speaks one version, so this is a server of its own: a source folder of its own (the settings and the navigation meshes lie in
it) and two databases of its own. `setup.bat` does not make one; follow [By hand](#by-hand-linux-or-without-the-script) with the changes below, on
Windows too. What works and what does not is in [The global client's mode](FORK.md#the-global-clients-mode). It was tried with our own full
build of the global exe, not with the original binary.

1. **Data.** Copy the `Data` folder of the last global client and add only `Server.m2d` and `Server.m2h` of the data pack. Unlike
   above, the client keeps its own `Xml.m2d` and `Xml.m2h` there: they hold the global client's items, maps and quests.
2. **Settings.** In `.env`: `CLIENT_VERSION=12`, `LOCALE=NA`, `MS2_DATA_FOLDER` (that copy, on Windows with `/` as in
   `C:/Maple2-global/`), and names for `DATA_DB_NAME` and `GAME_DB_NAME` that no other server uses. Leave `MS2_PLAYED_CLIENT_XML` out. The
   ingest and the servers stop with one line when the region, the data folder or a database is another client's.
3. **Ingest.** Run `Maple2.File.Ingest --missing-navmesh`. It needs up to 16 GB of memory and took about 20 minutes here. The submodule has no
   navigation mesh for 374 of the global maps, and a map without one cannot be entered; with `--missing-navmesh` the ingest builds 371 of them, which took
   6 minutes of that time (the other three are test maps without a floor), six maps at a time. (`--run-navmesh` builds the mesh of every map anew.) Build and start the servers after it, as above.
   With docker, comment out `MS2_DATA_FOLDER` and `DB_IP`, set `MS2_DOCKER_DATA_FOLDER` to the copy, run
   `docker compose --profile ingest run --rm file-ingest --missing-navmesh`, then `docker compose build` and `docker compose up -d`.
   The compose file names its containers and ports, so it runs one server on a computer, Korean or global.
4. **Client.** The global client has no login dialog: its launcher hands it a text, and the client sends that text. Start it with
   `MapleStory2.exe <login port> --stage=<server address> --nxapp=nxl`, never without `--stage`, and with a launcher library that
   hands over one of these:
   - a login ticket of this server (`POST /login/ticket`, see [the settings](#operator-settings)): the way for a server with
     other people on it;
   - an account name, only with `TEST_ACCOUNTS=true`: no password is asked, so only for a server nobody else can reach. A name that has a password
     (one used in MS2Godot, for example) is refused here.

   MS2Godot with the global client's `Data` folder works too. It has its own login dialog and needs no launcher:
   `--ip=<server address> --port=<login port>`. Players on both clients see each other.

## Operator settings

These are the environment variables this fork adds. Upstream's (database, addresses, `LANGUAGE`, `WEB_PORT`,
`INSTANCED_CONTENT`) are in `.env.example`. Every setting below is optional, and leaving it unset gives the default.

Ingest (`Maple2.File.Ingest`):

| Variable | Default | What it does |
|---|---|---|
| `LOCALE` | `KR` | The client's region (KR, NA, CN, JP, TH, TW). The ingest keeps the rows whose feature is on for it, and the servers read it too. Any other value stops the ingest and the servers. See [Data and ingest](FORK.md#data-and-ingest). |
| `MS2_PLAYED_CLIENT_XML` | unset | The `Xml.m2d` of the client you play, when it is another version than the data pack. The client-side rows are taken from it, and maps, npcs, items and missions that client lacks are left out. See [Data and ingest](FORK.md#data-and-ingest). |
| `MS2_PLAYED_CLIENT_OVERLAY` | unset | One or more directories (separated by `;`) of loose files laid out as in the played client's `Xml.m2d` (`table/na/...`, `itemdata/...`). They are read over that pack the way the client reads loose `Data/Xml` files over it. A file the pack has is replaced, a new one is added, and a later directory wins. Use it for files you add to your client, such as the survival tables below. A missing directory stops the ingest. |
| `MS2_PLAYED_CLIENT_EXPORTED` | unset | The `Resource/Exported.m2d` of the client you play; needs `MS2_PLAYED_CLIENT_XML`. The map entities and navmeshes are read from its xblocks. A file that is not an Exported pack, or one that lacks a map xblock of the data pack, stops the ingest. See [Data and ingest](FORK.md#data-and-ingest). |
| `MS2_DATA_FOLDER_UNCHANGED`, `MS2_PLAYED_CLIENT_XML_UNCHANGED` | unset | The game's own data folder and the played client's own `Xml.m2d`, when the two settings above name copies that a server pack was merged into and those copies were moved away from the links beside them. The ingest compares the skills and items of the two. With `DATA_PACK` set it finds them by itself. Without it, it stops when links lead to a pack with other skills or items; to import two versions of the game side by side, name the imported one itself here. See "The server's own data" in `FORK.md`. |
| `MS2_ORIGINAL_DROP_TABLE` | `0` | `1` reads only the server pack's original (KMS) monster and box drop table (`individualItemDrop_Final_Backup.xml`) instead of today's; the 726 boxes the original lacks are then left out. Unset, a KR ingest with `MS2_PLAYED_CLIENT_XML` already starts from the original box by box and keeps today's rows only for those 726; other ingests read today's table. Any value other than 0/1/true/false stops the ingest. See "Drop table base" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MS2_SERVER_OVERLAY` | unset | A directory of server pack files laid out as in `Server.m2d`. Its `WorldChampionBase.xml` is read instead of the pack's, and the rows of its `table/Server/NA/GameEvent.xml` replace the region's GameEvent rows of the same `gameEventID` (the KR copy on KR, the NA copy elsewhere), so you can run ended seasons and events again with new dates. See "World champion seasons and trophies" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MS2_SERVER_DATA` | unset | KR only. The folder of the fork's server data set, made once from your own `Server.m2d` with `server-data extract` and checked with `server-data verify`. The ingest checks every file against the shipped manifest and reads the set instead of `Server.m2d`; a missing, changed or extra file stops the ingest. A `.partial` file left by a stopped extract shows as "not in the manifest" until `server-data extract` is run again, which replaces it. Unset, `Server.m2d` is read. See "The fork's server data set" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MS2_REBUILT_TABLES` | unset | The server tables the ingest builds from the fork's own rules instead of reading them from `Server.m2d` (or `MS2_SERVER_DATA`): a comma separated list, or `all`. Known: `userStat` (base stats per job and level), `npcAi` (the battle AI of the npcs that name no AI file of their own) and `npcAiNamed` (the battle AI of the npcs that name one). Unset, every table is read from the pack. An unknown name stops the ingest. See "Rebuilt server tables" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MS2_FEATURE_ENV` | `Live` | The `feature_setting.xml` server type the features are read at: Dev, Qa, DevStage, Stage or Live. An unknown value stops the ingest. |
| `MS2_REPLAY_ATTEND_GIFT` | `0` | `1` replays one ended event of each type that the data pack has only ended rows of, moved to start on the ingest day with its own length: attendance gifts, the stamp card, sales, hot times, event arcades, the minigames, the item box, the snowman and others. See "Ended attendance event replay" in [Known not to work](FORK.md#known-not-to-work). |
| `MS2_REPLAY_EVENTS` | unset | Ended game event ids, comma separated, to run again from the ingest day with their own length, e.g. `320002` for the epic quest restart or the Mapleopoly boards `270001` to `270005`. An event the played client lacks an item or quest for is not replayed, with a line. A value that is not a list of ids stops the ingest. See "Ended event replay by id" in [Known not to work](FORK.md#known-not-to-work). |
| `MS2_SKIP_BROKEN_MAPS` | unset | Map names (xblock names), comma separated, that the ingest goes on without when their file cannot be read, e.g. `02100005_bf`. Such a map is left empty and cannot be played. Any other map that cannot be read stops the ingest and is named. |

Servers:

| Variable | Read by | Default | What it does |
|---|---|---|---|
| `MS2_BIND_IP` | all | loopback | The address every listener binds to. See [Two local changes](FORK.md#two-local-changes-a-server-operator-must-know). |
| `LOGIN_WAIT_SECONDS` | Login, Game | `30` | The seconds a new connection has to log in before it is closed. `0` turns this off. See "Connection limits" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MAX_CONNECTIONS`, `MAX_CONNECTIONS_PER_IP`, `MAX_WAITING_PER_IP` | Login, Game | `3000`, `200`, `20` | The connections each server process keeps open: in total, of one address, and of one address without a login. `0` turns a limit off. Raise the last two when all players come from one address (a proxy, a tunnel, Docker Desktop). |
| `MS2_SURVIVAL_CLIENT` | Game | on | `0` for stock KR clients: the survival lobby, season, queue state and survival game events are not sent. See [Maple Survival](FORK.md#maple-survival-mushking-royale). |
| `MS2_SURVIVAL_PLAYERS` | Game | `20` | The players a Mushking Royale match takes, 1 to 20. A lower value lets a match start with fewer players. |
| `MS2_CAST_CHECKS` | Game | `enforce` | `enforce` refuses a cast on cooldown (or a recharge skill's with no use ready) and what the other timing checks on casts and hits (motion, hits per attack, held-skill timing) find. `cooldown` refuses only the first and logs the rest, `log` refuses none of them (see "Attack speed and movement checks" in [Fixes so far](FORK.md#fixes-so-far-by-system)). The other cast checks always refuse. |
| `MS2_MOVE_CHECKS` | Game | on | A player whose position syncs, on foot or on a mount, move further than the move speed, the ride or a known skill or push allows is put back where the move started, and the move is not passed on. `log` only logs such a move. Read when the server starts. See "Attack speed and movement checks" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MS2_INTERACT_CHECKS` | Game | on | The end of an interaction with an object that comes before its cast can be over is refused. `log` only logs it. `enforce` also refuses such an end of a gather and such a use of a reactor, which are otherwise only logged. See "Interact cast time" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MS2_UPLOAD_TOKEN` | Web | log only | `refuse` refuses a picture or design upload whose address does not carry the token the login server gave the account at its last login. Otherwise it is only logged. Turn it on once every player has logged in since the update. |
| `MS2_PROGRESS_CHECKS` | Game | refuse | The checks on what counts for a player's progress. A request the original client cannot send is refused and logged. `log` only logs it. See "Progress checks" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MS2_PACKET_RATE` | Login, Game | on | `log` only logs what the packet budget of a connection and the bound on its packets waiting for a field would drop, hold back or disconnect. See "Packet budget" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MS2_ARROW_CHECKS` | Game | on | An arrow's hit pays only as far as the arrow can have flown since it was fired, and not behind a wall it would have stopped at. `log` only logs such hits, and they pay. See "How far an arrow has flown" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MS2_LOOK_CHECKS` | Login, Game | on | A hair, face, makeup, dye or hat placement the client's dialogs do not offer is refused and nothing changes. `log` only logs it, and the look is taken. A value that is not a number is always refused. See "Looks are checked against what the client offers" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MS2_CHAT_BURST`, `MS2_CHAT_REFILL_MS` | Game | `10`, `1000` | The chat lines (not whispers) a character may type at once, and the milliseconds one more comes back in. A burst or a refill time of `0` turns the limit off. A refused line gets the client's own spam notice. See "Rate limits" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MS2_WHISPER_BURST`, `MS2_WHISPER_REFILL_MS` | Game | `6`, `2000` | The same for whispers. |
| `MS2_TRADE_BURST`, `MS2_TRADE_REFILL_MS` | Game | `3`, `10000` | The same for trade requests. A refused request gets the client's "already requested" answer (Trade mode 14). A declined request still counts. |
| `MS2_MARKET_SEARCH_BURST`, `MS2_MARKET_SEARCH_REFILL_MS` | Game | `30`, `500` | The same for searches of the Meret Market and the Black Market (a page, a tab or a text asked for). A refused Meret Market search gets an empty page, a refused Black Market search the client's "not usable" notice. |
| `MS2_HOME_VISIT_BURST`, `MS2_HOME_VISIT_REFILL_MS` | Game | `15`, `2000` | The same for visits to a home (a visit request, a plot's door, a friend-home portal). A refused visit gets the client's "cannot visit" notice, or its move error at a friend-home portal. |
| `MS2_HOME_PASSWORD_BURST`, `MS2_HOME_PASSWORD_REFILL_MS` | Game | `10`, `10000` | The same for passwords typed for another player's home. A refused one is answered as a wrong password. |
| `MS2_HOME_LOAD_BURST`, `MS2_HOME_LOAD_REFILL_MS` | Game | `30`, `1000` | The same for loads of the home a character stands in, which the client asks for once per map load. A refused one is dropped. |
| `MS2_INVITE_BURST`, `MS2_INVITE_REFILL_MS` | Game | `30`, `2000` | The same for invites and mail to other players. A refused one gets the error its window has for an invite or a mail that fails. |
| `MS2_LOOKUP_BURST`, `MS2_LOOKUP_REFILL_MS` | Game | `60`, `250` | The same for requests that read the database or ask the World server (player info, names, the party finder, guild lists, the meso market, the world map). A refused one gets the window's error or an empty list. |
| `MS2_SAVE_BURST`, `MS2_SAVE_REFILL_MS` | Game | `60`, `500` | The same for a player's own changes that are stored at once (motto, title, home settings, layouts, skill book, guild settings). A refused change is not made. |
| `MS2_ABUSE_GM_EXEMPT` | Game | on | `off` checks GM characters by the chat, whisper, trade, market search, home visit, home password, home load, invite, lookup and save limits and `MS2_MOVE_CHECKS` like players (a test with GM accounts). |
| `MS2_DEBUG_FLOOD` | Game | off | `on` turns on the GM test hook `/debug flood`, which hands the server bursts of client packets to trigger these limits. Keep it off on a public server: a GM is not limited, so the hook could flood players. |
| `MS2_CONTENT_SHUTDOWN` | Game | none | Content ids (1 to 116, comma separated, decimal or `0x` hex) that the client turns off. It changes only the client's windows: the server does not refuse a shut content's requests. |
| `PCBANG_IP_RANGES` | Game | none | CIDR networks (comma separated) whose players get the PC bang bonus. |
| `CASH_TEST_CATALOG` | Game | off | `true` turns on a test cash shop catalog: the cash shop window lists its test products, shows the merets as the balance, and buys and gifts them for merets. Off, the window lists nothing. |
| `SERVER_EXTENSIONS` | Login, Game | on | `false` keeps the hello at its retail 19 bytes, so no client is offered an extension. On, only a client that answers the offer (MS2Godot) gets anything beyond retail packets. |
| `WEB_HTTPS_PORT`, `WEB_HTTPS_CERT`, `WEB_HTTPS_KEY` | Web | unset | An HTTPS listener with a PEM certificate chain and key, for the ticket login (`POST /login/ticket`) and the request for an account beside it (`POST /login/register`). The port without both files logs an error and serves no HTTPS. |
| `LOGIN_TICKET_URL` | Login | unset | The `https` address of that ticket endpoint. When set, login connections offer the ticket login to clients that take extensions. An address that is not `https` is ignored. |
| `PASSWORD_LOGIN` | Login | on | `false` refuses logins that carry a password (the original client's login dialog), so only ticket logins get in. Requests for an account (`MS2_REGISTER`) then come over HTTPS only, too. |
| `SESSION_HOLD_SECONDS` | Game | `60` | How long a character stays in the field after its connection was lost, so that its client can take the session back. Only for clients that take that extension (MS2Godot); `0` turns it off, at most `600`. |
| `SLOW_FIELD_UPDATE_MS` | Game | unset | Logs each update of a field that took at least this many milliseconds, with the map, the players in it and the parts that took longest. Unset or `0`: nothing is measured. For finding the cause of a lag; `100` is a good start. |
| `PACKET_COMPRESSION` | Game | on | `false` stops the offer of compressed packets to clients that take that extension (MS2Godot). On, such a player's packets take a quarter to a third of the traffic, for about 300 KB of memory and a little processor time each. |
| `SERVER_WINDOWS` | Game | unset | A folder with event boards (one `*.json` file each: goals of the day with a reward), which clients that take that extension (MS2Godot) show in their menu. Unset, nothing is offered and nothing is counted. The file format is in `FORK.md`, "Windows the server describes". |
| `DATA_PACK` | Login, Game, Web | unset | The folder of a built data pack (`list.json` and `files/`): items, maps, texts and pictures of this server, which clients that take that extension (MS2Godot) offer their player to load before the login. Unset, nothing is offered. How a pack is made, offered and changed is in `FORK.md`, "The server's own data". |
| `DATA_PACK_URL` | Login, Game, Web | the web server's, with `DATA_PACK_WEB` | The address where players find that folder (at most 500 characters, `https`, or `http` on the host the players connect to). |
| `DATA_PACK_WEB` | Login, Game, Web | `false` | `true`: the web server gives the folder out at `/server-data`, only the files its list names. |
| `SERVER_INFO` | Login | unset | A JSON file with what the server list of a client that takes that extension (MS2Godot) shows of this server before the login: a text, a picture, the Discord and website addresses, the players online, and the rates while they are raised. Unset, nothing is offered. The fields are in `FORK.md`, "What the server tells the list". |
| `LOGIN_TRIES_PER_ADDRESS` | World | `60` | Wrong password tries taken from one address in 5 minutes, over both logins (dialog and ticket). It also shares the places for password checks between the addresses when many log in at once (one address gets half of them at most). `0` turns both off; the limits per account (10 from one address, 60 from all) stay. |
| `NEW_ACCOUNTS_PER_ADDRESS` | World | `20` | Accounts one address may make in 24 hours, by a first login with a new id and by a request (`MS2_REGISTER`) together. `0` turns the limit off. |
| `MS2_REGISTER` | World, Login | `login` | How players get an account. `login`: a first login with a new id makes one, and so does the request of a client that can send it (MS2Godot). `window`: only the request does; a login with an unknown id is a wrong password. `off`: neither, the server takes no new accounts. Any other text counts as `off`, and both servers log a warning at their start. Set the same for both servers. |
| `TEST_ACCOUNTS` | World, Login | off | **For test servers only.** `true` makes every new account a GM with 9,999,999 merets, gives new characters 999,999,999 mesos, and takes logins with an empty id or password. The servers warn at start while it is on. |
| `PLAYER_STUN_REFUSES` | Game | casts | Not set, a skill cast from a player the server holds a stun effect on is refused (not a skill without a motion or an item's); an item use or a ride request is only logged. `1` refuses those two as well, `0` or `log` only logs all three. |
| `SKILL_GATE_LOG` | Game | off | `1` logs a cast the client's own checks would have stopped, by the state its client last reported. Nothing is refused. |
| `CHANNEL_CAPACITY` | all | `200` | Players per channel. It sets the server list's traffic bar and when a login is refused as a full server (GM accounts pass). |
| `MAINTENANCE_MESSAGE` | World | unset | Turns maintenance on at start with this text. Logins are refused with it (GM accounts pass). The GM command `maintenance` changes it while the server runs. |
| `RESTART_STOPS_SERVER` | World | off | `true`: at the time of a restart announced with the GM command `restart`, and after every player is saved and sent away, the channels and the World end their processes, for an owner whose service manager (or `restart: unless-stopped` in `compose.yml`) starts them again. The login and web servers run on. Off, the owner stops and starts the servers. |
| `DESIGN_LAB` | Game | `gm` | Who may use `/designlab` (a private room of the GameMaker map): `gm` GameMaster accounts, `all` any character of level 10 or above, `off` nobody. See "Design lab room" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `DESIGN_LAB_ROOMS` | Game | `50` | The most design lab rooms open at once per channel; `/designlab` is refused above it. |
| `NOTICE_BANNER`, `NOTICE_LOGIN` | World | off | `1` turns on the notice banner at field entry and the login notice at start. The GM command `noticedialog` changes them while the server runs. See "Notice config" in [Fixes so far](FORK.md#fixes-so-far-by-system). |
| `MAIL_ORPHANED_DOLL_ITEMS` | World | off | `1` mails the items of fitting dolls whose cube is gone back to their owners at world start. Unset, they are only logged. |
| `GAME_CHANNEL` | Game | unset | The channel id this Game server is started for (`0` with instanced content, else 1 and up). The World server gives it that id or none: while another Game server holds the id, it asks again for up to 150 s, then stops with exit code 3 (2 for a value that is not an id). Unset, the World server picks the id (the smallest free one). For several Game servers on one host started by a script. |
| `GRPC_BIND_IP` | World, Login, Game | loopback | The address the internal gRPC ports listen on. Unset, `MS2_BIND_IP` does not open them, except in a container whose `GRPC_*_IP` peers are other hosts (`compose.yml`). Set it when World, Login and Game run on several hosts, to an address of their private network; without a `GRPC_SECRET` the servers then do not start. |
| `GRPC_SECRET` | World, Login, Game, Web | unset | The same text on every server: World, Login and the Game servers then refuse an internal call without it. **Must be set** with `GRPC_BIND_IP`, and whenever the servers run on several hosts: an internal call needs no login, so whoever reaches a port without a secret can do all an admin can, the rates included. World, Login and Game do not start in these cases without one, nor with one shorter than 16 characters or a sample's text. `openssl rand -hex 32` makes one. It is not encrypted on the way, so keep these ports on a private network. |
| `GRPC_LOGIN_PORT`, `GAME_PORT_BASE`, `GRPC_CHANNEL_PORT_BASE` | all | 21000, 20002, 21002 | Ports that upstream fixes in the code. |
| `TST_CMD_FILE`, `TST_PKT_DIR` | Game; all | unset | **Test hooks. Never set them on a server others can reach.** `TST_CMD_FILE` runs chat commands from a file as the logged-in player. `TST_PKT_DIR` logs every packet the clients send, chat included. See [Two local changes](FORK.md#two-local-changes-a-server-operator-must-know). |

## Running a public server

- Leave `TEST_ACCOUNTS`, `TST_CMD_FILE`, `TST_PKT_DIR` and `MS2_DEBUG_FLOOD` unset. A server run with `TEST_ACCOUNTS` before
  has GM accounts: take the permission back with `perm remove`, or clear the accounts, before you open it.
- Run Release builds (`dotnet run -c Release`; the Docker images are). A Debug build stops at a failed check and can log
  whole packets.
- Publish only the client ports: Login 20001, the Game channels from 20002, and Web. The database and the gRPC ports
  (21000 and up) are for the servers themselves; keep them behind the firewall. The gRPC ports listen on loopback, also with
  `MS2_BIND_IP` set. Only for servers on several hosts, set `GRPC_BIND_IP` to an address of their private network. You must
  then set the same `GRPC_SECRET` on all of them (`openssl rand -hex 32` makes one): without it, whoever reaches one of these
  ports controls the server, so the servers do not start.
- Set `DB_PASSWORD` to your own password.
- The login dialog of the original client sends the password unencrypted. With `WEB_HTTPS_PORT` and `LOGIN_TICKET_URL`, clients
  that know the ticket login send it over HTTPS; `PASSWORD_LOGIN=false` then refuses the dialog.
- Anyone can make an account by logging in with a new id. `MS2_REGISTER=window` asks for the client's own request instead, so a
  mistyped id makes none; players of the original client cannot make one then. `off` closes the server to new accounts.
- Wrong passwords and new accounts are limited per address. If every player reaches the server with one address (a proxy,
  Docker Desktop), set `LOGIN_TRIES_PER_ADDRESS` and `NEW_ACCOUNTS_PER_ADDRESS` to `0`, and raise
  `MAX_CONNECTIONS_PER_IP` and `MAX_WAITING_PER_IP`.
- Web counts uploads, ranking requests, mentee searches and ticket logins (with requests for an account) per address, and reads no forwarded header. Behind a
  proxy all players share one count (60, 120, 10 and 30 a minute): publish Web directly, or use a proxy that keeps the client's address.
- Login and Game close a connection that does not log in, and limit the open ones (`LOGIN_WAIT_SECONDS`, `MAX_CONNECTIONS`).
  The defaults fit most servers; raise `MAX_CONNECTIONS` for more than 3000 players on one server process.
- Give the servers time to stop: a Game server stores every player's last save first, normally in seconds, for up to 130 s when
  the database is slow. `compose.yml` sets this (`stop_grace_period`: Game 150 s, World 60 s, Login 45 s); containers made before
  that get it when `docker compose up -d` makes them anew. Set the same in an own compose file, `docker run --stop-timeout` or
  service unit, as Docker otherwise kills after 10 s. Stop the Game servers before the World server; compose does.
- The log names staff who change permissions or bans (`perm`, `ban`, `unban`), by account id.

## Client data

Nothing from either game is in this repository or in MS2Recomp: bring your own KMS2 client data, and for Mushking
Royale a global (GMS) client's data too.

The restored client's data is built with `m2d patch` from MS2Recomp's
[`restore`](https://github.com/riyukuro/MS2Recomp/tree/restore) branch (`tools/m2d`, needs the .NET 8 SDK). It
applies the patch files in `tools/restore/patches/` to your own copies of the client packs:

- `survival-items`: the Mushking Royale skins and the pass and level reward items the KMS2 pack lacks, copied by id
  from the global client, with the skin table and the survival pass buffs.
- `string-names`: achievement names and NPC titles the KMS2 Korean table lacks.
- `daily-mission` (optional): the Daily Missions menu entries and window texts, for a server that turns the
  `DailyMission` feature on in its own `feature.xml`.

A patch holds no game data: it copies rows from your packs and stops without writing anything when your pack is not
the one it was made for. The restore branch's README ("Client data you supply") has the command, what each patch
changes, and the survival tables that you still put in as loose files yourself.

`m2d patch` writes loose files under its `--out` directory (`Xml/...`), which can be the client's own `Data`
directory, or with `--repack` patched copies of `Xml.m2d` and `Xml.m2h`. The ingest must read the same data the
client reads:

- Loose files: set `MS2_PLAYED_CLIENT_OVERLAY` to the `Xml` directory under `--out` (the client's `Data/Xml`), so
  the ingest reads them over the played pack as the client does.
- A repacked pack: set `MS2_PLAYED_CLIENT_XML` to the patched `Xml.m2d`.

The ingest reads the survival season, level and pass tables from the data pack's `table/na` (v1.3.2 has them), and
the skin table, the items and the names from the played pack with these files over it.

## Status

- **Works:** most of the game the KMS2 client reaches, in the 1,170 or so entries of
  [Fixes so far, by system](FORK.md#fixes-so-far-by-system): packet layouts checked against the client, combat and
  skills, items and enchanting, quests and events, guilds, housing, dungeons, PvP and the arenas, rankings, Mushking
  Royale with the restored client.
- **Partly:** what is listed with its reason under [Known not to work](FORK.md#known-not-to-work), and the "Not built"
  lines of [Maple Survival](FORK.md#maple-survival-mushking-royale) (squad-only matches, re-invite, the season window
  and rankings, revival of squad members). Some answers are chosen here because neither the client nor the data
  settles them; FORK says "Chosen here" for each.
- **Not built:** 18 packet sub-types the client can build still have no case in the server (two of them in a
  handler that exists: Shop 13 and a GM debug mode; three that the client never sends, such as the guild emblem
  text, Guild 65; 13 in nine opcodes with no handler); [Known not to work](FORK.md#known-not-to-work) lists them.

Most changes are checked by tests only. Some were also tried in a game, for example with two MS2Godot clients on a
fork channel. The commit says which: many have a `Live try:` line, and most of those say it was not run.

## How changes are made

The changes in this fork are written by AI agents. Before a change is published it passes automatic checks (commit
author, message and leak scans), an AI review of its diff, a Release build of the servers and the full test suite
with the KR and NA locales. No person reviews the code, and most changes have not been tried in a live game. Where a
change was tried live, its commit says so.

## Links

- [FORK.md](FORK.md): every change, by system
- [Database migrations](FORK.md#database-migrations)
- [GM level](FORK.md#gm-level) and [GM-only packets](FORK.md#gm-only-packets)
- [Errata in commit subjects](FORK.md#errata-in-commit-subjects)
- Licence: AGPL-3.0, as upstream ([LICENSE](LICENSE))

## Upstream

[![Ask DeepWiki](https://deepwiki.com/badge.svg)](https://deepwiki.com/MS2Community/Maple2)

# MapleStory2 Server Emulator

This is an open source MapleStory2 server emulation project created in C#. It is being developed completely for educational purposes only. This software is being provided "as-is", completely for free. As a result, we, nor anybody who chooses to contribute, are not responsible for any damages or other liability as a result of this software.

Setup Guide: [https://github.com/MS2Community/Maple2/wiki/Prerequisites](https://github.com/MS2Community/Maple2/wiki/Prerequisites)

Join the [community discord](https://discord.gg/r78CXkUmuj)! - Updated as of 9/28/2024
