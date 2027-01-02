# Chat commands

## Contents

- [Commands by permission](#commands-by-permission)
  - [None](#permission-none): [`/designlab`](#designlab), [`/hostalarm`](#hostalarm), [`/hostball`](#hostball), [`/hostgravity`](#hostgravity), [`/roll`](#roll), [`/survey`](#survey)
  - [Alert](#permission-alert): [`/alert`](#alert)
  - [StringBoard](#permission-stringboard): [`/stringboard`](#stringboard)
  - [EventManagement](#permission-eventmanagement): [`/noticedialog`](#noticedialog), [`/reset`](#reset), [`/termtag`](#termtag)
  - [Ban](#permission-ban): [`/ban`](#ban), [`/baninfo`](#baninfo), [`/banword`](#banword), [`/report`](#report), [`/restrict`](#restrict), [`/unban`](#unban)
  - [SpawnItem](#permission-spawnitem): [`/item`](#item), [`/pet`](#pet)
  - [SpawnNpc](#permission-spawnnpc): [`/npc`](#npc)
  - [Debug](#permission-debug): [`/anim-npc`](#anim-npc), [`/cc`](#cc), [`/coord`](#coord), [`/debug`](#debug), [`/field`](#field), [`/field-war`](#field-war), [`/freecam`](#freecam), [`/home`](#home), [`/itembox`](#itembox), [`/mapleopoly`](#mapleopoly), [`/mob-attack`](#mob-attack), [`/notice`](#notice), [`/pvp-zone`](#pvp-zone), [`/reactor`](#reactor), [`/resetcooldown`](#resetcooldown), [`/trigger`](#trigger), [`/tutorial`](#tutorial), [`/world-boss`](#world-boss)
  - [Quest](#permission-quest): [`/quest`](#quest)
  - [Warp](#permission-warp): [`/dungeon`](#dungeon), [`/goto`](#goto), [`/warp`](#warp)
  - [Find](#permission-find): [`/find`](#find)
  - [PlayerCommands](#permission-playercommands): [`/player`](#player)
  - [GameMaster](#permission-gamemaster): [`/buff`](#buff), [`/insignia`](#insignia), [`/kill`](#kill), [`/pcbang`](#pcbang), [`/pvpintro`](#pvpintro), [`/title`](#title)
  - [Admin](#permission-admin): [`/balance`](#balance), [`/disconnect`](#disconnect), [`/maintenance`](#maintenance), [`/perm`](#perm), [`/rates`](#rates), [`/restart`](#restart), [`/shutdown`](#shutdown)
- [Client GM command lines](#client-gm-command-lines)
  - [Warp](#client-gm-lines-warp): [`/addfield`](#addfield), [`/movefield`](#movefield)
  - [GameMaster](#client-gm-lines-gamemaster): [`/clearinven`](#clearinven), [`/manufacturingmastery`](#manufacturingmastery), [`/petevolutionpoint`](#petevolutionpoint), [`/recalluser`](#recalluser), [`/toggledeathpower`](#toggledeathpower), [`/toggleinvisiblefromnpc`](#toggleinvisiblefromnpc)

## Commands by permission

### Permission: None

No permission needed: every player can use these.

#### `/designlab`

Open your design lab room.

Who can use it: Every account has the command. The server setting `DESIGN_LAB` decides who the lab takes: `gm` (the default) GameMaster accounts, `all` any character of level 10 or above, `off` nobody. A lab opens only from an ordinary field, not from a dungeon, a home, a PvP match or an instance.

Usage: `/designlab [command]`

##### `/designlab browse`

List published projects: [new|top|friends|mine] [page] [search].

Usage: `/designlab browse [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab cube`

Place a cube: item x y z [rotation 0, 90, 180 or 270].

Usage: `/designlab cube [numbers...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `numbers` | int list (one or more) | no | Item id, cells and rotation. |

##### `/designlab delete`

Delete a project: id.

Usage: `/designlab delete [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab fill`

Fill a box with cubes: item x1 y1 z1 x2 y2 z2 [rotation 0, 90, 180 or 270].

Usage: `/designlab fill [numbers...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `numbers` | int list (one or more) | no | Item id, cells and rotation. |

##### `/designlab hide`

GM: hide a published project: id.

Usage: `/designlab hide [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab join`

Join a party member's design lab room: [owner name].

Usage: `/designlab join [owner]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `owner` | text | no | The room owner's name; may be left out when one party member is in a room. |

##### `/designlab kick`

Send a guest out of your design lab room for this run: name.

Usage: `/designlab kick [name]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `name` | text | no | The guest's name. |

##### `/designlab leave`

Leave your design lab room.

Usage: `/designlab leave`

##### `/designlab load`

Load a project: id.

Usage: `/designlab load [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab play`

Load a published project to play: id.

Usage: `/designlab play [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab projects`

List your projects.

Usage: `/designlab projects [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab publish`

Publish a project as a new version: id [description].

Usage: `/designlab publish [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab rate`

Rate a published project you cleared: id score (1-5).

Usage: `/designlab rate [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab rename`

Rename a project: id name.

Usage: `/designlab rename [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab report`

Report a published project: id reason (1 offensive, 2 copied, 3 broken, 4 spam, 5 other).

Usage: `/designlab report [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab save`

Save the room to the project it holds: [name] (a new project when it holds none).

Usage: `/designlab save [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab saveas`

Save the room as a new project: name.

Usage: `/designlab saveas [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab start`

Reset the room to the project and run its script.

Usage: `/designlab start [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab stop`

Stop the script; your cubes stay.

Usage: `/designlab stop [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab uncube`

Remove the cube at x y z, or every cube.

Usage: `/designlab uncube [numbers...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `numbers` | int list (one or more) | no | Item id, cells and rotation. |

##### `/designlab unhide`

GM: unhide a published project: id.

Usage: `/designlab unhide [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

##### `/designlab unpublish`

Withdraw your published project: id.

Usage: `/designlab unpublish [words...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `words` | text list (one or more) | no | Project id and name. |

#### `/hostalarm`

Send a message to all players in the map

Who can use it: Only the owner of a home, inside that home. Anywhere else it does nothing.

Not shown in the in-game `/commands` list.

Usage: `/hostalarm [message...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `message` | text list (one or more) | no | Message to send to all players in the map |

#### `/hostball`

Spawn a ball in the map

Who can use it: Only the owner of a home, inside that home. Anywhere else it does nothing.

Not shown in the in-game `/commands` list.

Usage: `/hostball [size]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `size` | float | no | Size of the ball. Default: `1`. |

#### `/hostgravity`

Change the gravity of the map

Who can use it: Only the owner of a home, inside that home. Anywhere else it does nothing.

Not shown in the in-game `/commands` list.

Usage: `/hostgravity <gravity>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `gravity` | float | yes | Gravity value to set |

#### `/roll`

Roll a random number between 1 and 100

Who can use it: Any player, but only inside a home: everyone in the map sees the roll. Elsewhere it does nothing (rolling outside homes is switched off in the code).

Not shown in the in-game `/commands` list.

Usage: `/roll`

#### `/survey`

Creates a survey

Who can use it: Only the owner of a home, inside that home. Anywhere else it does nothing.

Not shown in the in-game `/commands` list.

Aliases: `/poll`

Usage: `/survey [options...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `options` | text list (one or more) | no | Survey options |

### Permission: Alert

Needs the `Alert` permission.

#### `/alert`

Send alert to the entire server.

Usage: `/alert [message...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `message` | text list (one or more) | no | Message to display (cannot be empty) |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--flag`, `-f` | int | `1` | Flags set for alert type. Possible flags are:<br>1 - Message<br>4 - Alert<br>16 - Mint<br>64 - MessageBox<br>128 - Disconnect after OK.<br>512 - LargeAlert<br>1024 - Banner |
| `--duration`, `-d` | int | `10000` | Duration in milliseconds. Only used if flag has LargeAlert. |

### Permission: StringBoard

Needs the `StringBoard` permission.

#### `/stringboard`

Manage string board events (scrolling text top left).

Usage: `/stringboard <command>`

##### `/stringboard add`

Add string board event.

Usage: `/stringboard add [message...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `message` | text list (one or more) | no | Message of string board. |

##### `/stringboard list`

List all string boards.

Usage: `/stringboard list`

##### `/stringboard remove`

Remove string board event.

Usage: `/stringboard remove <id>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | id of string board. |

### Permission: EventManagement

Needs the `EventManagement` permission.

#### `/noticedialog`

The notice banner and the login notice.

Usage: `/noticedialog <command>`

##### `/noticedialog banner`

The notice banner at each player's first field entry: on, off, or show (to every player now).

Usage: `/noticedialog banner <action>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `action` | text | yes | on, off, show |

##### `/noticedialog login`

The login notice in the lobby: on or off.

Usage: `/noticedialog login <action>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `action` | text | yes | on, off |

##### `/noticedialog status`

Show the notice config.

Usage: `/noticedialog status`

#### `/reset`

Force a reset for this player (daily/weekly/monthly).

Usage: `/reset <type>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `type` | text | yes | Type of reset: daily, weekly, or monthly |

#### `/termtag`

Start or end an event term on this channel.

Usage: `/termtag <command>`

##### `/termtag end`

End a running term now.

Usage: `/termtag end <name>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `name` | text | yes | The term name. |

##### `/termtag list`

List the running terms.

Usage: `/termtag list`

##### `/termtag start`

Start a term now, for &lt;minutes&gt; (default 1440).

Usage: `/termtag start <name> [minutes]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `name` | text | yes | The term name, e.g. NurturingGhostCats. |
| `minutes` | int | no | Minutes until the term ends. Default: `1440`. |

### Permission: Ban

Needs the `Ban` permission.

#### `/ban`

Ban a player by character name.

Usage: `/ban <character> [reason...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `character` | text | yes | Target character name. |
| `reason` | text list (one or more) | no | Optional reason words. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--type`, `-t` | text | `account` | Ban type: account \| ip \| hw (default: account). |
| `--duration`, `-d` | text |  | Duration in days (e.g. 1d, 7d, 30d). Omit for permanent |

#### `/baninfo`

Show all active bans for a character.

Usage: `/baninfo <character>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `character` | text | yes | Target character name. |

#### `/banword`

The chat ban-word list: list, add, remove.

Usage: `/banword <command>`

##### `/banword add`

Add a ban word, masked with * unless --block or --replace.

Usage: `/banword add <word> [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `word` | text | yes | The word (a phrase in quotes). |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--block`, `-b` | flag |  | Hide the whole chat line. |
| `--replace`, `-r` | text |  | Show this text instead of the word. |

##### `/banword list`

List the ban words.

Usage: `/banword list`

##### `/banword remove`

Remove a ban word by its id (banword list).

Usage: `/banword remove <id>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | The word's id. |

#### `/report`

Player reports: list, read, close, mute, ban.

Usage: `/report <command>`

##### `/report ban`

Ban the reported character's account (ban) and close the report.

Usage: `/report ban <id> [reason...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | long | yes | Report id (report list). |
| `reason` | text list (one or more) | no | Reason words (default: report &lt;id&gt;). |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--duration`, `-d` | text |  | Duration in days (e.g. 1d, 7d). Omit for permanent. |

##### `/report close`

Close a report.

Usage: `/report close <id> [note...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | long | yes | Report id (report list). |
| `note` | text list (one or more) | no | Note words, for the log. |

##### `/report list`

List the newest open reports.

Usage: `/report list [options]`

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--all`, `-a` | flag |  | Closed reports too. |
| `--count`, `-n` | int | `20` | How many, 1..100. |

##### `/report mute`

Mute the reported character's account (restrict kind 6) and close the report.

Usage: `/report mute <id> <duration> [reason...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | long | yes | Report id (report list). |
| `duration` | text | yes | Duration, e.g. 30m, 12h, 7d. |
| `reason` | text list (one or more) | no | Reason words (default: report &lt;id&gt;). |

##### `/report read`

Show one report.

Usage: `/report read <id>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | long | yes | Report id (report list). |

#### `/restrict`

Account restrictions (chat, UGC, mail...).

Usage: `/restrict <command>`

##### `/restrict add`

Restrict an account.

Usage: `/restrict add <character> <kind> <duration> [reason...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `character` | text | yes | Target character name. |
| `kind` | int | yes | Kind 2..8 or 10: 2 Penalty (chat, trade, UGC...), 3, 4 Citation (UGC), 5, 6 chat, 7 mail. |
| `duration` | text | yes | Duration, e.g. 30m, 12h, 7d. |
| `reason` | text list (one or more) | no | Reason words. |

##### `/restrict extend`

Lengthen or shorten a restriction.

Usage: `/restrict extend <id> <duration> [reason...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | long | yes | Restriction id (restrict list). |
| `duration` | text | yes | Change, e.g. 1d or 2h. |
| `reason` | text list (one or more) | no | Reason words. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--shorten`, `-s` | flag |  | Shorten by the duration instead. |

##### `/restrict list`

List an account's live restrictions.

Usage: `/restrict list <character>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `character` | text | yes | Target character name. |

##### `/restrict remove`

Lift a restriction.

Usage: `/restrict remove <id> [reason...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | long | yes | Restriction id (restrict list). |
| `reason` | text list (one or more) | no | Reason words. |

#### `/unban`

Remove bans by ID.

Usage: `/unban <banId> [more...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `banId` | long | yes | Ban ID to remove (see baninfo) |
| `more` | long list (one or more) | no | Optional additional ban IDs. |

### Permission: SpawnItem

Needs the `SpawnItem` permission.

#### `/item`

Item spawning.

Usage: `/item <id> [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Id of item to spawn. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--amount`, `-a` | int | `1` | Amount of the item. |
| `--rarity`, `-r` | int | `0` | Rarity of the item, 1 and up (0 keeps the item's own rarity). |
| `--drop` | flag |  | Drop item instead of adding to inventory |
| `--roll-max` | flag |  | Max roll stats. |
| `--enchant` | int | `0` | Enchant level 0..15 (gear only). |
| `--limit-break` | int | `0` | Limit break level 0..the item's maximum (gear only; no enchant with it). |
| `--socket` | int | `-1` | Unlocked sockets 0..5 (gear only; -1 leaves the item's own). |
| `--gem` | int list |  | A gem item id for an unlocked socket, in order, 0 for an empty one (repeat or list; gear only). |
| `--stat` | text list |  | A bonus stat as clientStatId=value, in the random group (repeat; gear only). |
| `--special` | text list |  | A bonus special ability as clientSpecialId=value, in the random group (repeat; gear only). |
| `--bonus-clear` | flag |  | Clear the rolled random options, so only the --stat/--special lines stay. |

#### `/pet`

Hungry field pet spawning.

Usage: `/pet <id>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Id of pet to spawn. |

### Permission: SpawnNpc

Needs the `SpawnNpc` permission.

#### `/npc`

Npc spawning.

Usage: `/npc <id> [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Id of npc to spawn. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--amount`, `-a` | int | `1` | Amount of the npc. |
| `--no-ai` | flag |  | Spawn NPC without AI. |

### Permission: Debug

Needs the `Debug` permission.

#### `/anim-npc`

Animate npc.

Usage: `/anim-npc [id] [animation] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | no | Object id of npc to animate. |
| `animation` | text | no | Animation to play. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--duration` | int | `-1` | Duration of animation in milliseconds. |

#### `/cc`

Show a player's state and crowd control effects.

Usage: `/cc [options]`

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--target`, `-t` | text |  | Target player by name; default yourself. |

#### `/coord`

Move to specified coordinates. You can use ~2, ~-2, or ~+2 to move relative to the current position.

Usage: `/coord [x] [y] [z] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `x` | text | no | X Coordinate (use ~ for relative). |
| `y` | text | no | Y Coordinate (use ~ for relative). |
| `z` | text | no | Z Coordinate (use ~ for relative). |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--force`, `-f` | flag |  | Skip validation and move to the specified position. |
| `--block`, `-b` | flag |  | Interpret relative coordinates as block offsets (multiplied by block size). |

#### `/debug`

Debug information management.

Usage: `/debug <command>`

##### `/debug ai`

Toggles displaying npc AI debug info.

Usage: `/debug ai [enable]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `enable` | true/false | no | Enables & disables debug messages. Prints all AI state if true. Default: `true`. |

##### `/debug anims`

Prints player animation info.

Usage: `/debug anims [enable]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `enable` | true/false | no | Enables & disables debug messages. Prints all animation state if true. Default: `true`. |

##### `/debug flood`

Hands a burst of client packets to the server (abuse check test).

Usage: `/debug flood [args...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `args` | text list (one or more) | no | tape on\|hold\|off; chat &lt;type&gt; &lt;count&gt; &lt;text&gt;; whisper &lt;count&gt; &lt;name&gt; &lt;text&gt;; trade &lt;count&gt; [name]; replay &lt;op&gt; &lt;count&gt; |

##### `/debug logout`

Logs out.

Usage: `/debug logout`

##### `/debug packet`

Sends a raw packet to the server.

Usage: `/debug packet [packet...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `packet` | text list (one or more) | no | The raw packet to send. |

##### `/debug print-inventory`

Print player inventory items.

Usage: `/debug print-inventory <tab>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `tab` | text | yes | Inventory tab to print. One of: Gear, Outfit, Mount, Catalyst, FishingMusic, Quest, Gemstone, Misc, LifeSkill, Pets, Consumable, Currency, Badge, Lapenshard, Fragment |

##### `/debug query`

Tests entity spatial queries.

Usage: `/debug query <command>`

###### `/debug query block`

Searches for the block under the player.

Usage: `/debug query block`

###### `/debug query fluids`

Searches for nearby fluids.

Usage: `/debug query fluids [x] [y] [z]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `x` | float | no | How far along the x axis to search from the player. Default: `300`. |
| `y` | float | no | How far along the y axis to search from the player. Default: `300`. |
| `z` | float | no | How far along the z axis to search from the player. Default: `300`. |

###### `/debug query sellable`

Searches for nearby sellable tiles.

Usage: `/debug query sellable [x] [y] [z]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `x` | float | no | How far along the x axis to search from the player. Default: `300`. |
| `y` | float | no | How far along the y axis to search from the player. Default: `300`. |
| `z` | float | no | How far along the z axis to search from the player. Default: `300`. |

###### `/debug query spawns`

Searches for nearby valid mob spawn points.

Usage: `/debug query spawns [radius]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `radius` | float | no | Sphere radius of query. Default: `300`. |

###### `/debug query vibrate`

Searches for nearby vibrate objects.

Usage: `/debug query vibrate [x] [y] [z]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `x` | float | no | How far along the x axis to search from the player. Default: `300`. |
| `y` | float | no | How far along the y axis to search from the player. Default: `300`. |
| `z` | float | no | How far along the z axis to search from the player. Default: `300`. |

##### `/debug reload-plots`

Request a reload for all plots in world for current map.

Usage: `/debug reload-plots`

##### `/debug reloadcommands`

Reloads all registered commands.

Usage: `/debug reloadcommands`

##### `/debug reset-home`

Resets the player's home to default values.

Usage: `/debug reset-home`

##### `/debug resolve`

Try to resolve packet

Usage: `/debug resolve <opcode>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `opcode` | text | yes | The packet opcode to try resolve. |

##### `/debug skills`

Prints player skill packet info.

Usage: `/debug skills [enable]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `enable` | true/false | no | Enables & disables debug messages. Prints all skill cast packets if true. Default: `true`. |

#### `/field`

Field information.

Usage: `/field [command]`

##### `/field entity`

Prints entity info.

Usage: `/field entity <id>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | ObjectId of the entity. |

##### `/field spawnpoints`

Prints all spawn points in the map.

Usage: `/field spawnpoints`

#### `/field-war`

Field war debugging.

Aliases: `/fieldwar`

Usage: `/field-war <command>`

##### `/field-war list`

List the field wars.

Usage: `/field-war list`

##### `/field-war start`

Open a field war now as its time event does (announce on every channel).

Usage: `/field-war start <id>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Field war id (from 'field-war list'). |

#### `/freecam`

Enables a free cam user interface.

Usage: `/freecam [options]`

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `toggle` | text | `on` | Enable free cam. "on" or "off". Typed without dashes. |

#### `/home`

Home commands.

Usage: `/home <command>`

##### `/home exp`

Set home decoration exp.

Usage: `/home exp <exp>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `exp` | int | yes | Decoration exp. |

##### `/home level`

Set home decoration level.

Usage: `/home level <level>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `level` | int | yes | Decoration level. |

##### `/home plot`

Contract an open outdoor plot on this map without paying, or 'clear' to release it.

Usage: `/home plot [command] [number] [days]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `number` | int | no | Plot number (0 for the lowest open plot on this map). Default: `0`. |
| `days` | int | no | Contract length in days (1 to 365). Default: `30`. |

###### `/home plot clear`

Release the current character's outdoor plot contract.

Usage: `/home plot clear`

##### `/home setexp`

Set home decoration exp.

Usage: `/home setexp <exp>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `exp` | int | yes | Decoration exp. |

#### `/itembox`

Open or close an ItemBox event window on this channel.

Usage: `/itembox <command>`

##### `/itembox end`

Close the running ItemBox event window on this channel.

Usage: `/itembox end`

##### `/itembox start`

Open a KR ItemBox event window on this channel for &lt;minutes&gt; (default 30).

Usage: `/itembox start [minutes] [id]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `minutes` | int | no | Window length in minutes (1 to 1440). Default: `30`. |
| `id` | int | no | KR ItemBox event id (620001-620004; 0 for 620004). Default: `0`. |

#### `/mapleopoly`

Mapleopoly testing.

Usage: `/mapleopoly <command>`

##### `/mapleopoly start`

Run an ended Mapleopoly board on this channel from now on.

Usage: `/mapleopoly start [id]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | no | The board's event id (0: the last one with rounds). Default: `0`. |

#### `/mob-attack`

Make the nearest mob (or --object) use a skill on you.

Usage: `/mob-attack [skillId] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `skillId` | int | no | Skill id for the mob to use. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--level`, `-l` | short | `1` | Skill level. |
| `--object`, `-o` | int |  | Object id of the mob; default the nearest living mob. |

#### `/notice`

Send a notice packet with a StringCode for testing.

Usage: `/notice <code> [args...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `code` | int | yes | StringCode integer value |
| `args` | text list (one or more) | no | Optional string arguments for the string code |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--flag`, `-f` | int | `5` | Notice flags (default: Message\|Alert = 5) |

#### `/pvp-zone`

PvP zone testing.

Aliases: `/pvpzone`

Usage: `/pvp-zone <command>`

##### `/pvp-zone start`

Start this map's team or guild PvP zone now with you in it.

Usage: `/pvp-zone start [guild]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `guild` | long | no | Guild battle only: the other guild's id (0: none). Default: `0`. |

#### `/reactor`

Start or stop a Reactor game event on this channel.

Usage: `/reactor <command>`

##### `/reactor start`

Start a Reactor game event on this channel.

Usage: `/reactor start <eventId> [fields...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `eventId` | int | yes | Reactor game event id from reactor.xml (e.g. 900051 or 900080). |
| `fields` | text list (one or more) | no | Field ids (comma or space separated; omit for current field). |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--daily`, `-d` | int | `3` | Daily reward count per character (1 to 1000). |
| `--minutes`, `-m` | int | `30` | Window length in minutes (1 to 1440). |

##### `/reactor stop`

Stop the running Reactor game event on this channel.

Aliases: `end`

Usage: `/reactor stop [eventId]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `eventId` | int | no | Reactor game event id to stop (0 for the running Reactor event). Default: `0`. |

#### `/resetcooldown`

End all skill cooldowns.

Usage: `/resetcooldown`

#### `/trigger`

Manage triggers for current map.

Usage: `/trigger <command>`

##### `/trigger list`

List all triggers

Usage: `/trigger list`

##### `/trigger load`

Run a test trigger on this field

Usage: `/trigger load <name>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `name` | text | yes | Test trigger file name, without .xml |

##### `/trigger reset`

Reset a specific trigger

Usage: `/trigger reset <triggerName> [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `triggerName` | text | yes | Name of the trigger to reset |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--state`, `-s` | int | `-1` | State index to set |

##### `/trigger run`

Run a trigger function

Usage: `/trigger run <functionName> [parameters...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `functionName` | text | yes | Name of the function to run |
| `parameters` | text list (one or more) | no | Parameters to pass to the function |

#### `/tutorial`

Tutorial management.

Usage: `/tutorial <command>`

##### `/tutorial reward`

Receive tutorial reward.

Usage: `/tutorial reward <type>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `type` | `Type` | yes | Type of tutorial reward. |

#### `/world-boss`

World boss debugging.

Aliases: `/boss`

Usage: `/world-boss <command>`

##### `/world-boss despawn`

Force despawn the active world boss on the current map.

Usage: `/world-boss despawn`

##### `/world-boss list`

List all world bosses and their status.

Usage: `/world-boss list`

##### `/world-boss next`

Show the next world bosses that will spawn.

Usage: `/world-boss next`

##### `/world-boss spawn`

Force spawn a field boss on the current map.

Usage: `/world-boss spawn <id>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Metadata ID of the boss to spawn (from 'boss list'). |

##### `/world-boss start`

Start a world boss now as its schedule does (announce + spawn on every channel).

Usage: `/world-boss start <id>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Metadata ID of the boss to start (from 'boss list'). |

##### `/world-boss warp`

Warp to a boss's target map.

Usage: `/world-boss warp <id>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Metadata ID of the boss to warp to. |

### Permission: Quest

Needs the `Quest` permission.

#### `/quest`

Modify a quest's state.

Usage: `/quest <id> [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Id of quest to modify. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--state`, `-s` | `QuestState` | `None` | State of the quest. |

### Permission: Warp

Needs the `Warp` permission.

#### `/dungeon`

Make and enter a dungeon room by room id.

Usage: `/dungeon <id> [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Id of the dungeon room (Table/DungeonRoom). |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--party`, `-p` | flag |  | Make the room for your party (you must lead it). |

#### `/goto`

Map warping by name or player.

Usage: `/goto <command>`

##### `/goto map`

Go to map by name.

Usage: `/goto map [name...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `name` | text list (one or more) | no | Name of the map. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--index`, `-i` | int | `-1` | Index of the map to warp to. |

##### `/goto player`

Go to player.

Usage: `/goto player <name>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `name` | text | yes | Name of the player. |

#### `/warp`

Map warping.

Usage: `/warp <id> [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Id of map to warp to. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--portal`, `-p` | int | `-1` | Id of portal to teleport to. |

### Permission: Find

Needs the `Find` permission.

#### `/find`

Search database for ids.

Usage: `/find <command>`

##### `/find achievement`

Search by querying metadata.

Usage: `/find achievement [query...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `query` | text list (one or more) | no | Search query. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--page`, `-p` | int |  | Page of query results. |

##### `/find item`

Search by querying metadata.

Usage: `/find item [query...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `query` | text list (one or more) | no | Search query. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--page`, `-p` | int |  | Page of query results. |

##### `/find map`

Search by querying metadata.

Usage: `/find map [query...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `query` | text list (one or more) | no | Search query. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--page`, `-p` | int |  | Page of query results. |

##### `/find npc`

Search by querying metadata.

Aliases: `mob`

Usage: `/find npc [query...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `query` | text list (one or more) | no | Search query. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--page`, `-p` | int |  | Page of query results. |

##### `/find quest`

Search by querying metadata.

Usage: `/find quest [query...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `query` | text list (one or more) | no | Search query. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--page`, `-p` | int |  | Page of query results. |

##### `/find skill`

Search by querying metadata.

Usage: `/find skill [query...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `query` | text list (one or more) | no | Search query. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--page`, `-p` | int |  | Page of query results. |

### Permission: PlayerCommands

Needs the `PlayerCommands` permission.

#### `/player`

Player management.

Usage: `/player <command>`

##### `/player birthday`

Set the account birthday (month and day; 0 0 clears it).

Usage: `/player birthday <month> <day>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `month` | int | yes | Month, 1-12 (0 clears). |
| `day` | int | yes | Day of the month (0 clears). |

##### `/player currency`

Add currency to player.

Usage: `/player currency <currency> <amount>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `currency` | text | yes | Type of currency to add: meso, meret, valortoken, treva, rue, havifruit, reversecoin, mentortoken, menteetoken, starpoint, mesotoken. |
| `amount` | long | yes | Amount of currency to add. |

##### `/player exp`

Add player experience.

Usage: `/player exp <exp>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `exp` | long | yes | Exp amount. |

##### `/player info`

Prints player info.

Usage: `/player info`

##### `/player inventory`

Manage player inventory.

Usage: `/player inventory <command>`

###### `/player inventory clear`

Clear player inventory.

Usage: `/player inventory clear <tab>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `tab` | text | yes | Inventory tab to clear. One of: Gear, Outfit, Mount, Catalyst, FishingMusic, Quest, Gemstone, Misc, LifeSkill, Pets, Consumable, Currency, Badge, Lapenshard, Fragment |

###### `/player inventory expand`

Expand player inventory.

Usage: `/player inventory expand <tab>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `tab` | text | yes | Inventory tab to expand. One of: Gear, Outfit, Mount, Catalyst, FishingMusic, Quest, Gemstone, Misc, LifeSkill, Pets, Consumable, Currency, Badge, Lapenshard, Fragment |

###### `/player inventory slots`

Get inventory slots information.

Usage: `/player inventory slots <tab>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `tab` | text | yes | Inventory tab to get information for. Use 'all' for all tabs or one of: Gear, Outfit, Mount, Catalyst, FishingMusic, Quest, Gemstone, Misc, LifeSkill, Pets, Consumable, Currency, Badge, Lapenshard, Fragment |

##### `/player job`

Set player job.

Usage: `/player job <jobcode> [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `jobcode` | `JobCode` | yes | JobCode of the player. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `awakening` | flag |  | Awakening job advancement. Typed without dashes. |

##### `/player level`

Set player level.

Usage: `/player level <level>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `level` | short | yes | Level of the player. |

##### `/player mastery`

Set player mastery.

Usage: `/player mastery <command>`

###### `/player mastery addexp`

Add player mastery experience.

Usage: `/player mastery addexp <mastery> <exp>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `mastery` | `MasteryType` | yes | MasteryType of the player. |
| `exp` | int | yes | Experience points to add. |

###### `/player mastery level`

Set player mastery level.

Usage: `/player mastery level <mastery> <level>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `mastery` | `MasteryType` | yes | MasteryType of the player. |
| `level` | int | yes | Level of the mastery. |

###### `/player mastery setexp`

Set player mastery experience.

Usage: `/player mastery setexp <mastery> <exp>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `mastery` | `MasteryType` | yes | MasteryType of the player. |
| `exp` | int | yes | Experience points to set to. |

##### `/player prestige`

Sets prestige level

Usage: `/player prestige <level>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `level` | int | yes | Prestige level of the player. |

##### `/player skillpoint`

Add skill points to player.

Usage: `/player skillpoint <points> [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `points` | int | yes | Skill points to add. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--rank`, `-r` | short | `0` | Job rank to add points to. (0 for normal, 1 for awakening) |

##### `/player statpoint`

Add attribute points to the player.

Usage: `/player statpoint <points>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `points` | int | yes | Attribute points to add. |

##### `/player trophy`

Add trophy to player.

Usage: `/player trophy <id> [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | text | yes | ID of the trophy to add to the player. Use 'all' to unlock all trophies. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--grade`, `-g` | short | `0` | Grade of the trophy to claim. Defaults to the maximum grade available. |

### Permission: GameMaster

Needs the `GameMaster` permission (`Alert`, `StringBoard`, `EventManagement`, `Ban`, `Warp`, `PlayerCommands` together).

#### `/buff`

Add buff to player.

Usage: `/buff <id> [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Id of buff to activate. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--level`, `-l` | int | `1` | Buff level. |
| `--stack`, `-s` | int | `1` | Amount of stacks on the buff. |
| `--duration`, `-d` | int | `-1` | Duration of the buff in seconds. |
| `--all`, `-a` | flag |  | Apply to all players in the field. |
| `--target`, `-t` | text |  | Target player by name. |
| `--remove`, `-r` | flag |  | Remove buff from target. |
| `--npc`, `-n` | int |  | Apply to a monster instead (not with --all or --target): its object id, or 0 for the nearest living one. |

#### `/insignia`

Set the player's insignia

Usage: `/insignia <insigniaId>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `insigniaId` | short | yes | The ID of the insignia to set |

#### `/kill`

Kill NPCs/Mobs/Players

Usage: `/kill <command>`

##### `/kill all`

Kill all NPCs in map.

Usage: `/kill all [options]`

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--npc`, `npc` | flag |  | Kill only npcs. |
| `--mob`, `mob` | flag |  | Kill only mobs. |

##### `/kill near`

Kill mobs/npcs within a given range.

Usage: `/kill near [options]`

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--distance`, `-d` | int | `150` | Radius to kill mobs/npcs. |

##### `/kill player`

Kill specific player in field.

Usage: `/kill player <name>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `name` | text | yes | Name of player. |

#### `/pcbang`

Set the PC bang grade

Usage: `/pcbang <grade>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `grade` | int | yes | The PC bang grade (0 = none) |

#### `/pvpintro`

Show a rank duel intro to yourself

Usage: `/pvpintro <kind> [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `kind` | text | yes | round, fight, win, lose, draw or perfect |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--ms`, `-m` | int | `5000` | Time on screen (ms) |
| `--round`, `-r` | int | `1` | The round number (round) |

#### `/title`

Gain the title

Usage: `/title <titleId>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `titleId` | int | yes | The ID of the title to gain |

### Permission: Admin

Needs the `Admin` permission (every flag).

#### `/balance`

The server's tables of prices, costs and limits.

Usage: `/balance <command>`

##### `/balance reload`

Read them again from the database, on every channel.

Usage: `/balance reload`

#### `/disconnect`

Disconnect players

Aliases: `/dc`

Usage: `/disconnect [characterName] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `characterName` | text | no | The name of the character to disconnect |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--all`, `-a` | flag |  | Disconnect all players. |

#### `/maintenance`

Refuse player logins with a maintenance message (GMs still log in).

Usage: `/maintenance <command>`

##### `/maintenance off`

Allow player logins again.

Usage: `/maintenance off`

##### `/maintenance on`

Refuse player logins, showing &lt;message&gt;.

Usage: `/maintenance on [message...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `message` | text list (one or more) | no | The message shown at login. |

##### `/maintenance status`

Show whether logins are refused.

Usage: `/maintenance status`

#### `/perm`

Set/Remove admin permissions.

Usage: `/perm <command>`

##### `/perm remove`

Remove permission on a player.

Usage: `/perm remove <player> <flag>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `player` | text | yes | Player Name. |
| `flag` | int | yes | Permission Flag. Possible flags:<br>None (0)<br>Alert (1)<br>StringBoard (2)<br>EventManagement (4)<br>Ban (8)<br>SpawnItem (16)<br>SpawnNpc (32)<br>Debug (64)<br>Quest (128)<br>Warp (256)<br>Find (512)<br>PlayerCommands (1024)<br>GameMaster (1295)<br>Admin (2147483647) |

##### `/perm set`

Set permission on a player.

Usage: `/perm set <player> <flag>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `player` | text | yes | Player Name. |
| `flag` | int | yes | Permission Flag. Possible flags:<br>None (0)<br>Alert (1)<br>StringBoard (2)<br>EventManagement (4)<br>Ban (8)<br>SpawnItem (16)<br>SpawnNpc (32)<br>Debug (64)<br>Quest (128)<br>Warp (256)<br>Find (512)<br>PlayerCommands (1024)<br>GameMaster (1295)<br>Admin (2147483647) |

##### `/perm view`

View permissions on a player.

Usage: `/perm view <player>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `player` | text | yes | Player Name. |

#### `/rates`

The server's rates of experience, mesos and drops.

Usage: `/rates [command]`

##### `/rates event`

Rates from a start to an end; what is not named is the lasting rate.

Usage: `/rates event [command] [options]`

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--all`, `-a` | text |  | Every rate, as 2, 1.5 or 1.5x. |
| `--kill`, `-k` | text |  | Experience of monsters. |
| `--quest`, `-q` | text |  | Experience of quests. |
| `--meso`, `-m` | text |  | Mesos of monsters and quests. |
| `--drop`, `-d` | text |  | Items of monsters. |
| `--start`, `-s` | text |  | When it starts: "yyyy-MM-dd HH:mm" or HH:mm. Without it, now. |
| `--end`, `-e` | text |  | When it ends: "yyyy-MM-dd HH:mm" or HH:mm. |
| `--hours` | double |  | How many hours it lasts, in the place of an end. |

###### `/rates event off`

End the event, or take a planned one back.

Usage: `/rates event off`

##### `/rates off`

Every rate 1x, and no event.

Usage: `/rates off`

##### `/rates set`

Lasting rates; what is not named stays as it is.

Usage: `/rates set [options]`

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--all`, `-a` | text |  | Every rate, as 2, 1.5 or 1.5x. |
| `--kill`, `-k` | text |  | Experience of monsters. |
| `--quest`, `-q` | text |  | Experience of quests. |
| `--meso`, `-m` | text |  | Mesos of monsters and quests. |
| `--drop`, `-d` | text |  | Items of monsters. |

#### `/restart`

Announce a server restart in &lt;minutes&gt;; given again, move it.

Usage: `/restart [command] <minutes> [reason...] [options]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `minutes` | int | yes | Minutes until the players are sent away. |
| `reason` | text list (one or more) | no | What the players read. |

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `--down`, `-d` | int | `10` | Minutes the server is expected to be down. |

##### `/restart cancel`

Take the announced restart back; once the server is down for it, open the login again.

Usage: `/restart cancel`

##### `/restart status`

The announced restart.

Usage: `/restart status`

#### `/shutdown`

Shutdown and maintenance notices to all players (no server is stopped).

Usage: `/shutdown <command>`

##### `/shutdown cancel`

Stop the shutdown countdown notices.

Usage: `/shutdown cancel`

##### `/shutdown maintenance`

A maintenance box, then the players' clients quit (GMs get a notice).

Usage: `/shutdown maintenance [message...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `message` | text list (one or more) | no | The message. |

##### `/shutdown notice`

A system notice.

Usage: `/shutdown notice [message...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `message` | text list (one or more) | no | The message. |

##### `/shutdown quit`

A message box, then the players' clients quit (GMs get a notice).

Usage: `/shutdown quit [message...]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `message` | text list (one or more) | no | The message. |

##### `/shutdown time`

Announce a shutdown in &lt;minutes&gt;; clients post notices 30, 15 and 5 minutes before.

Usage: `/shutdown time <minutes>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `minutes` | int | yes | Minutes until the shutdown. |

## Client GM command lines

The client's own GM tools (the map window, the item window, hotkeys and debug buttons) send these lines. Each needs the permission named in its section below.

### Client GM lines: Warp

Needs the `Warp` permission.

#### `/addfield`

Move to a field (the client's GM map window sends this one as an add; the server treats it as a move).

Usage: `/addfield <id> [flag]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Id of the field. |
| `flag` | int | no | Sent as 1 by the world map; not used. Default: `0`. |

#### `/movefield`

Move to a field (the client's GM map window).

Usage: `/movefield <id> [flag]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `id` | int | yes | Id of the field. |
| `flag` | int | no | Sent as 1 by the world map; not used. Default: `0`. |

### Client GM lines: GameMaster

Needs the `GameMaster` permission (`Alert`, `StringBoard`, `EventManagement`, `Ban`, `Warp`, `PlayerCommands` together).

#### `/clearinven`

Empty the inventory (the client's GM item window).

Usage: `/clearinven`

#### `/manufacturingmastery`

Not implemented (the client's mastery debug button).

Usage: `/manufacturingmastery [recipeId] [kind]`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `recipeId` | int | no | Id of the recipe. Default: `0`. |
| `kind` | text | no | Empty, or magicscroll. |

#### `/petevolutionpoint`

Set a pet's evolution points (the client's debug buttons).

Usage: `/petevolutionpoint <petUid> <point>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `petUid` | long | yes | Uid of the pet item. |
| `point` | long | yes | Evolution points to set. |

#### `/recalluser`

Invite a player to your place.

Usage: `/recalluser <name>`

| Argument | Type | Required | Description |
| --- | --- | --- | --- |
| `name` | text | yes | Name of the player. |

#### `/toggledeathpower`

Your hits kill monsters (GM hotkey).

Usage: `/toggledeathpower`

#### `/toggleinvisiblefromnpc`

Monsters ignore you (GM hotkey).

Usage: `/toggleinvisiblefromnpc`
