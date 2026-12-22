# WARCRY Duel

Unity project (Netcode for GameObjects 2.11.2, legacy Input Manager, no Cinemachine).

## Networking architecture (read before touching any networked script)

- The game runs as a **dedicated server**, not a host: `MainMenuManager.cs` calls
  `NetworkManager.Singleton.StartServer()`, never `StartHost()`. The server process
  is not itself a connected client — `IsServer == true` but `IsClient == false` there.
- Exactly two players connect, and they are assumed to land on **client IDs 1 and 2**
  (the dedicated server occupies `NetworkManager.ServerClientId == 0`). This is a hard
  assumption throughout the codebase, e.g. `CameraManager.cs`'s camera-switch `switch`,
  and `Multiplayer_Player.cs` comparing `playerID == 1` / `== 2` directly.
- **Never assume the server is also a player.** Code gated on `IsOwner` or on a
  specific client ID correctly never runs on the server, by design (see `Multiplayer_Player.Update()`:
  `if (!IsOwner) { return; }`). A `default:` branch in a client-ID switch generally
  means "this is the server, not an unexpected player" here — it is not dead code to
  delete. `CameraManager.EnableDirectorCamera()` is the server-only branch of that
  switch.
- Not everything needs to be networked. The director/free-fly spectator camera
  (`DirectorCamera.cs`) is a plain `MonoBehaviour`, not a `NetworkBehaviour` — it only
  affects the server's own local window and has zero gameplay effect, so there is
  nothing to synchronize. Before adding `NetworkVariable`s, RPCs, or `NetworkBehaviour`
  to something new, check whether other clients actually need to know about it at all.

### Server hosting & matchmaking (Edgegap + Unity Matchmaker + Cloud Code)

- The dedicated server is **not hand-started** per match — it's a Linux server
  build deployed to **Edgegap** (currently the free tier), spun up on demand
  per match. Clients never dial an Edgegap address directly; they go through
  **Unity Matchmaker**, with **Unity Cloud Code** as the middleman that talks
  to Edgegap on Matchmaker's behalf.
- Flow: each client calls `MatchmakerService.Instance.CreateTicketAsync(...)`
  (`MainMenuManager.FindMatch()`, queue `"ranked-queue"`) and polls it via
  `PollMatchmakerTicket()` → `MatchmakerService.Instance.GetTicketAsync(...)`.
  Matchmaker pairs tickets and hands them to Cloud Code, which bundles the
  matched tickets and calls Edgegap to allocate/start a server instance for
  that match. Edgegap returns an IP:port, which Cloud Code relays back through
  Matchmaker as an `IpPortAssignment` on each client's ticket.
- Once `PollMatchmakerTicket()` sees the ticket's value is an
  `IpPortAssignment`, it calls `UnityTransport.SetConnectionData(ip, port)` and
  `NetworkManager.StartClient()` — this is the **only** place a client learns
  the server's address; there is no other discovery path.
- The Cloud Code module that actually talks to Edgegap is **not in this Unity
  project** — `Assets/EdgegapBridge.ccmr` is just a pointer
  (`modulePath: ..\EdgegapBridge\EdgegapBridge.sln`) to an external solution.
  Don't go looking for the matchmaking-to-Edgegap glue code inside
  `Assets/Scripts`; it lives in that separate Cloud Code project.
- On the dedicated-server build (`DEDICATED_SERVER` preprocessor symbol),
  `MainMenuManager.Awake()` skips anonymous sign-in and instead reads the port
  Edgegap assigned from the `ARBITRIUM_PORT_GAMEPORT_INTERNAL` environment
  variable, binds `UnityTransport` to `0.0.0.0` on that port, and calls
  `StartServer()` unconditionally — this is what turns the Edgegap container
  into an NGO dedicated server rather than a normal client build.
- `MainMenuManager`'s `DEDICATED_SERVER`-gated backfill fields
  (`backfillTicketId`, `acceptBackfillTicketsTimer`, `autoAllocateTimer`,
  `alreadyAutoAllocated`) are declared but have no logic consuming them yet —
  treat backfill (adding a player to an in-progress match via Matchmaker) as
  **not implemented**, not just dormant.
- `PayloadAllocation` (bottom of `MainMenuManager.cs`) mirrors the JSON payload
  shape the Cloud Code/Edgegap allocation uses (`MatchProperties`,
  `GeneratorName`, `QueueName`, `PoolName`, `EnvironmentId`,
  `BackfillTicketId`, `MatchId`, `PoolId`) but nothing in this file currently
  (de)serializes into it — it documents the Cloud Code contract more than it
  is used by this code.
- `FindLocalMatch()` / `StartLocalServer()` (gated by the `localTesting`
  inspector flag) bypass all of this — direct `StartClient()`/`StartServer()`
  with no ticket, no Matchmaker, no Edgegap — for local testing without
  burning free-tier allocations.
- **The Edgegap app's port *name* is a hardcoded string contract, not just a
  number.** `EdgegapAllocator.Poll()` looks up the ready deployment's port by
  name — `deploymentStatus.Ports.TryGetValue("gameport", ...)` — and
  `MainMenuManager.Awake()` reads the port to bind from the environment
  variable `ARBITRIUM_PORT_GAMEPORT_INTERNAL`, which Edgegap derives as
  `ARBITRIUM_PORT_<NAME>_INTERNAL` from that same port's **Name** field in the
  Edgegap dashboard (Ports panel), not from the port number. Both sides only
  work if that dashboard field is literally `gameport`. If it's left as the
  default (whatever the listen-port number is, e.g. `7777`), `Poll()` can
  never find the port and always returns `PollStatus.Error`, and
  `MainMenuManager.Awake()`'s env var read comes back null — symptoms:
  Matchmaker sees tickets, Edgegap shows the deployment as created and
  running, but clients never get an `IpPortAssignment` and never connect.
  This exact mismatch (port named `7777` instead of `gameport`) is what broke
  matchmaking in practice — check this dashboard field first if "server
  creates fine but clients never connect" recurs.

### Authority / ownership rules

- Only the **server** may mutate authoritative game state (figurine stats, board
  state, turn state). Client-originated input always goes through a `[ServerRpc]`,
  which validates against `ServerRpcParams.Receive.SenderClientId` — never trust a
  client-supplied ID or name for authorization, only the RPC's own sender field.
  See `Multiplayer_Player.PlayerInteractServerRpc` for the pattern used throughout.
- `IsOwner` gates client-local input/UI logic (don't run another client's input
  handling locally). `IsServer` gates authoritative game-state logic. These are two
  different checks for two different purposes — don't substitute one for the other.
  A `NetworkBehaviour` can be `IsOwner == false` and `IsServer == true` at the same
  time on the server process.
- `[ServerRpc]` methods can be called by any client that owns the object they're
  defined on — a client can call one with arbitrary arguments, so server-side RPC
  handlers must re-validate (turn order, team ownership, move legality), not just
  trust that the call happened. Several `DetectXFigure` methods in
  `Multiplayer_Player.cs` double as this validation layer; don't bypass them.

### State sync conventions actually used here

- This project does **not** lean on `NetworkVariable` for most state. The dominant
  pattern is: server validates and mutates its own copy of the state, then tells
  clients what happened via `[ClientRpc]`, and clients independently resolve the
  same `GameObject` by name (`GameObject.Find(...)`) to apply it. `NetworkObjectReference`
  is used instead of `GameObject.Find` when the exact spawned network object's
  identity must cross the RPC boundary reliably (see `SelectOwnFigurineClientRpc`,
  `BattleStartClientRpc`).
- If you introduce real shared, continuously-changing state, prefer `NetworkVariable`
  over inventing a new RPC-plus-`GameObject.Find` pair — but match whatever pattern
  the surrounding code in that file already uses rather than mixing both styles in
  the same feature.
- `NetworkObjectReference` is the right fix for a name-collision-prone RPC *except*
  when the RPC fires in the same server tick as that object's own `Spawn()` call.
  `NetworkObjectReference.TryGet()` depends on Netcode's spawn-registration
  bookkeeping having settled on the receiving client, which is not guaranteed yet
  at that point, and `TryGet()` fails silently rather than throwing. A plain
  `GameObject.Find` by the Instantiate()-given name only needs the GameObject to
  exist, which is guaranteed before any RPC on it can run - safer for this one
  spawn-then-immediately-RPC pattern specifically (see `Fortification`/
  `FortificationClientRpc` in `Multiplayer_Player.cs`). For anything else -
  referencing an object that was already spawned earlier - `NetworkObjectReference`
  remains the right call.
- `GameObject.Find(name)` by convention relies on **unique, stable GameObject names**
  across the scene. Renaming a networked object at runtime (several `*ClientRpc`
  methods do this, e.g. `FortificationClientRpc`) is load-bearing — don't casually
  rename objects without checking what later looks them up by their old name.
- `Figurine.Start()` subscribes to several **static** events (`Multiplayer_GameManager.OnChangeTurn`,
  `EndCombatEvent`, `Multiplayer_Player.OnBattleStart`, `PlayerUI.OnEndTurn`) and
  `Figurine.OnDestroy()` unsubscribes all of them. Any new static-event subscription
  added to `Figurine` (or anything with a similarly non-trivial lifetime, like a
  spawned/despawned wall or temporary object) needs a matching unsubscribe on
  destroy, or a destroyed instance stays in that event's invocation list forever.
  If invoking the dead subscriber then throws, every subscriber registered *after*
  it in that list silently stops being invoked too — permanently, every future
  firing, not just once. This is exactly what broke Decay ticking for the
  Fortification rock wall on its second cast: the first rock's still-subscribed
  `InflictStatusEffect` threw (calling an RPC on an already-despawned
  NetworkBehaviour) and silently blocked every figurine subscribed after it.

### Move effect processing (`InitiatingMoveEffects` / `*MoveEffect` coroutines)

- `Multiplayer_GameManager.InitiatingMoveEffects(attacker, defender)` loops over
  **both** players' `moveEffects` dictionaries by reassigning one shared local,
  `moveEffectPlayer`: first `attacker` (checking the attacker's own queued
  effects), then `defender` (checking effects queued onto the defender's
  figurine, e.g. `GrowingFlames`, which `MoveManager.cs` adds to the *target's*
  `incomingEffect` so it can spread from where that target is standing).
  So `moveEffectPlayer` is **not** "the player who used the move" — it's
  "whichever player's queue is currently being processed," and it changes
  mid-loop.
- Effect-handler methods like `GrowingFlamesMoveEffect` therefore derive a
  **separate** local, `moveEffectUser`, as whichever of `attacker`/`defender`
  is *not* `moveEffectPlayer` — that one is always the actual move-user. These
  two variables look similar and are often both in scope at once, but they are
  not interchangeable:
  - Excluding the move-user's own figure (don't hit yourself) → compare against
    `moveEffectUser`.
  - Excluding the move-user's **allies** (don't hit your own team) → also
    compare against `moveEffectUser.playerBattleFigure.Team`, never
    `moveEffectPlayer.playerBattleFigure.Team`. Since there are only two teams,
    swapping these doesn't throw or error — it silently inverts the filter
    (only ever matching the mover's own team instead of the opposing one).
    This exact mix-up caused Ignitus's Growing Flames to hit allies instead of
    enemies after an ally-exclusion filter was added.

### Defeat handling is queue-plus-flush, not immediate

- `Figurine.Defeated()` doesn't remove a figure from the board itself — it
  just sets `isDefeated = true` and fires `DefeatedEvent`, which
  `SectionManager.FigureDefeated` uses to *queue* the figure into
  `defeatedFigurines`. The actual board-to-infirmary move only happens when
  something else later calls `SectionManager.SendUnitsToInfirmary()`, which
  flushes that queue. `isDefeated` itself gates nothing in
  `Multiplayer_Player`'s selection/move/attack detection — the only real
  block is whether `CurrentSpacePos` has actually been changed to an
  Infirmary tile yet, which only happens once the queue is flushed.
- `SendUnitsToInfirmary` is wired to several unrelated trigger events
  (`Multiplayer_GameManager.EndCombatEvent`, `PlayerUI.OnEndTurn`,
  `Multiplayer_Player.OnCompletedExternalMove`, `Figurine.OnStopMoving`).
  For combat deaths this is fine — `EndCombatEvent` reliably flushes the
  queue right after. But a death with **no such event naturally following
  it soon** leaves a 0-HP figure fully selectable/movable on the board until
  one eventually fires. This is what broke status-effect kills (e.g. Burn
  ticking a figure to 0 via `Figurine.InflictDebuffCoroutine`, which runs
  off `Multiplayer_GameManager.OnChangeTurn` as the turn changes, well
  before any of those four events would naturally fire) — the figure stayed
  on the board and interactable until the player happened to move some
  other figure. Fixed by adding a dedicated `Figurine.OnDefeatedByStatusEffect`
  event, fired right next to `Defeated()` in both status-effect coroutines,
  that `SectionManager` also subscribes to — so a status-effect kill flushes
  the queue immediately instead of waiting on an unrelated event.
- Don't "fix" this class of bug by subscribing `SendUnitsToInfirmary`
  directly to `Figurine.DefeatedEvent` itself. Primary combat damage
  (`MoveManager`'s `Slash`/`Block`/etc.) also calls the same `TakeEffect()` →
  `Defeated()` path, but much earlier than the player should see the figure
  actually vanish — `EndCombatCoroutine` deliberately waits 2.5s for the
  arena battle animation before despawning stand-ins and moving figures back,
  *then* fires `EndCombatEvent`. Flushing on `DefeatedEvent` directly would
  yank a combat-killed figure to the infirmary mid-animation, and could race
  `EndCombatCoroutine`'s own repositioning of an already-moved/despawned
  figure. Any new "defeat should flush immediately" case needs its own
  narrowly-scoped event like `OnDefeatedByStatusEffect`, not a blanket hook
  on `DefeatedEvent`.

## Shared rules and the bot's model of the game

- `Assets/Scripts/GameRules.cs` holds rule calculations used by both the real game
  and the offline bot: damage and defense, Attack Up, status tick amounts and timing, the Wait
  rule, which moves a figure can pick in a fight, reachable tiles, and where the
  infirmary bench shuffle starts. Change a rule there and both sides follow.
- `Assets/Scripts/Bot/` is the bot's own plain C# copy of the game (`BotGameState`),
  used to look ahead. It shares `GameRules` but repeats the sequencing the game
  spreads across coroutines: fight timing, move effects, External Moves, the
  infirmary. A new move or status effect, or a change to that sequencing, needs a
  matching change in `BotGameState` (an unknown move logs a warning on capture).
- To confirm the two still agree, start an offline match in the editor and run
  `WarcryBot.BotModelCheck.Run(turns, timeScale, seed, "PREFIX")`: it plays both
  sides at random and logs `PREFIX MISMATCH` lines wherever the model's prediction
  differs from what the game did.

## Figurine data layer

- `FigurineData.cs` is a `[CreateAssetMenu]` ScriptableObject (`figurineName`,
  `currentHealth`, `totalHealth`, `movementPoints`, `move1-3`) that **nothing in
  `Assets/Scripts` reads or writes**. It is dead. The actual runtime fields with
  the same names live directly on the `Figurine` `NetworkBehaviour` itself, set
  per prefab instance in the scene (see the memory on setting these as scene
  prefab overrides). Don't try to make figurines "data-driven" by wiring up
  `FigurineData` — the real per-figurine data source is the `Figurine` component
  instance, not this orphaned asset type.
- Moves and abilities are dispatched by **string name**, not by reference or
  enum. `MoveManager.UseMoveCoroutine` does
  `StartCoroutine(move.moveName.Replace(" ", ""), parameters)` — it calls a
  private `IEnumerator` method on `MoveManager` whose method name must exactly
  match the `FigurineMove.moveName` field with spaces stripped (e.g.
  `"Shuriken Throw"` → `ShurikenThrow()`). `Figurine.TakeEffect`'s passive-ability
  check and `MoveManager.CheckForAbilities` do the same against
  `FigurineAbility.abilityName` via plain `switch` statements. There is no
  compile-time link between the asset and the code: renaming a move's display
  text, or a typo in either place, makes `StartCoroutine(string)` silently log a
  Unity warning and do nothing — no exception. Adding a new figurine move or
  ability means adding a correctly-named method/`case` to match the asset's
  name field exactly, not the other way around.

## Status effects: one timing rule, and `PersistentEffects` opts out

- Every effect, damage included, ticks at the **end of its owner's turn** (driven by
  `OnChangeTurn`, so the other player's turn has already begun). An effect gained during
  the owner's own turn skips that turn's tick (`Figurine.freshEffects`), so each stack
  lasts through the end of the owner's next turn. Always add effects with
  `Figurine.GainBuff` / `GainDebuff`, not by writing to the dictionaries, or a new one
  loses a stack too early. `BotGameState.Gain` is the bot's copy.

- Every status effect normally loses one stack per turn via `buffs[statusEffect]--`
  / `debuffs[statusEffect]--` in `Figurine.InflictBuffCoroutine` /
  `InflictDebuffCoroutine`, and is removed once it hits 0. Both coroutines check
  `FigurineEffect.PersistentEffects.Contains(statusEffect)` first and `yield
  break` immediately if true, skipping the decrement/removal entirely.
  Currently only `Lifesteal` is in that set, and it is only ever cleared by an
  explicit move effect (`DeceptiveEnergy`'s `SelfBuffsToRemove`). Adding a new
  effect to `PersistentEffects` means it will **never expire on its own** —
  something else in the moveset must explicitly remove it, or it accumulates
  forever once applied.

## `Figurine.canReceiveEffects`: units that are objects, not creatures

- Off for the Fortification rock (set on `Rock_Spawnable.prefab`), on for every other
  figurine by default. Such a unit still takes damage, but `TakeEffect` skips every
  status change (gained or removed), and Fruitful Fury, Cleansing Rose and Rejuvinate
  refuse it as a target. The rock's own Decay is written straight into `debuffs` when
  it's placed, so it still ticks down and knocks the rock out. Before this, Cleansing
  Rose on your own rock removed its Decay and the rock stayed forever.
- A new external move or status source that targets a figure directly (not through
  `TakeEffect`) needs the same check, and so does its copy in `BotGameState`.
- `isAbleToFight` (also off for the rock): the figure can be attacked but never starts a
  fight (`DetectAttackFigure`, `BotGameState.CanAttackWith`). In a fight it gets the Empty
  Move, whose `MoveManager.EmptyMove` coroutine does nothing but land `TakeEffect` on the
  other figure. Every fight move must do that: the other figure's own queued effects
  (Smokebomb's block and Stealth, Block, Enduring Defense) only apply then, and before
  `EmptyMove` existed they stayed queued and fired in a later fight.

## Bench / infirmary logic runs redundantly on all three peers, not server-authoritatively

- Unlike the move/combat path (server validates → mutates → `ClientRpc`
  informs), `SectionManager.Start()` subscribes `FigureDefeated` /
  `SendUnitsToInfirmary` to shared static events (`Figurine.DefeatedEvent`,
  `EndCombatEvent`, `PlayerUI.OnEndTurn`, etc.) with **no `IsServer`/`IsOwner`
  gate at all**. Since those events fire identically on the server and both
  clients, all three processes independently run the full bench-reshuffling
  loop in `SendToInfirmary` — mutating `currentHealth`, `isDefeated`, and
  calling `unitFigure.MoveFigure(...)` as a plain local method call, not
  through a `ServerRpc`. This only stays consistent because the computation is
  deterministic and all three peers see the same replicated inputs; it's a
  different sync convention than the one documented above (one authoritative
  actor + RPC), and would break if this logic ever depended on anything
  peer-specific (randomness, timing, physics) instead of purely replicated
  state. The one part that *is* correctly server-gated is the `if (IsServer)`
  check around `NetworkObject.Despawn()` for spawnable figurines — don't assume
  the rest of the method follows the same gating just because that one line
  does.

## Cinematic / director camera (added for recording footage)

- `Assets/Scripts/DirectorCamera.cs` — free-fly camera (WASD + QE, hold right mouse
  to look around, Shift to move faster). Local-only, not networked.
- `Assets/Editor/CameraTools/DirectorCameraSetup.cs` — `Tools > Camera > Create
  Director Camera` menu item. Adds the `Director Camera` GameObject (Camera +
  AudioListener + `DirectorCamera`) to the currently open scene the same way the
  existing player cameras are set up. Run once per battle scene, then save the scene.
- `CameraManager.cs` enables this camera automatically on the server instance only
  (the `default:` branch of its client-ID switch) and disables it on actual player
  clients, so players never see or control it.
