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
  off `Multiplayer_GameManager.OnChangeTurn` at the *start* of a turn, well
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
