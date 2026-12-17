# Upstream notes — how ASF's idle pipeline actually works

Hand-verified against **ASF 6.3.7.0** on 2026-07-09 and re-verified against **ASF 7.0.0.12**
(the pinned submodule) on 2026-12-16. Every fact below was read from source, not the wiki. `pregate/check_upstream_assumptions.ps1` pins
the load-bearing ones (A1–A4); this file is the map from each assertion to the source.
File paths are relative to the `ArchiSteamFarm/` submodule.

## The idle pipeline

Everything funnels through private `Bot.ResetGamesPlayed()` (`ArchiSteamFarm/Steam/Bot.cs:3913`):

- Guards: returns unless `IsConnectedAndLoggedOn && !CardsFarmer.NowFarming`; when
  `GamesPlayedWhileIdle` is non-empty it additionally requires `IsPlayingPossible`, waits
  2s (callback-ordering guard), and honors `MinFarmingDelayAfterBlock` after a
  playing-elsewhere block.
- Then: `ArchiHandler.PlayGames(BotConfig.GamesPlayedWhileIdle, BotConfig.CustomGamePlayedWhileIdle)`.
  With an **empty** GPWI it still calls `PlayGames([])` — i.e. it actively clears the
  played-games state. That is why our batch write must always be able to land after it.

Call sites:

| Where | When | File:line |
|---|---|---|
| `Bot.OnFarmingStopped()` | every farming stop/finish | Bot.cs:1641 |
| `Bot.CheckOccupationStatus()` | account freed, farmer did not resume | Bot.cs:1063 |

ASF 6.3.7.0 had a third site, in `OnLoggedOn` (logon while the farmer is paused). ASF 7
removed it (upstream 949285ff4): that case now arrives through the first
`PlayingSessionStateCallback` of the session, see "Session start" below.

## Event ordering (assertion A1)

```csharp
// Bot.cs:1640
internal async Task OnFarmingStopped(CancellationToken cancellationToken = default) {
    await ResetGamesPlayed(cancellationToken).ConfigureAwait(false);                    // ASF writes (clears) first
    await PluginsCore.OnBotFarmingStopped(this, cancellationToken).ConfigureAwait(false); // then plugins run
}
```

`Bot.OnFarmingFinished(farmedSomething)` (Bot.cs:1624) calls `OnFarmingStopped()` first,
then fires `PluginsCore.OnBotFarmingFinished`. So in every farming-transition path, plugin
event handlers run **after** ASF's own games-played write — our write lands last.

## The went-idle signal (assertion A2)

`CardsFarmer.StartFarming()` (`Steam/Cards/CardsFarmer.cs:347`) takes the
`FarmingInitializationSemaphore` and delegates to `StartFarmingInternally()` (line 1512,
split out in ASF 7 by upstream 42a791a73), which calls `Bot.OnFarmingFinished(false)` on
both nothing-to-farm paths (lines 1519, 1532). That call now runs while the semaphore is
held, so plugin handlers for it must not wait on farmer state: ours only queue background
work. Per the
`IBotCardsFarmerInfo` doc: *"This method will also be called when there is nothing to
idle or idling is unavailable."* This is our primary trigger.

## The one uncovered transition

When the user stops playing on their real client, `OnPlayingSessionState` /
`OnSharedLibraryLockStatus` (Bot.cs:3615/3642) → `CheckOccupationStatus()` (Bot.cs:1046)
→ `CardsFarmer.Resume(false)` (CardsFarmer.cs:310, under the farming semaphore since ASF 7).
If `Resume` returns **false** without starting farming
(`!userAction && !ShouldResumeFarming`, CardsFarmer.cs:330, or permanently paused),
`ResetGamesPlayed()` runs with **no plugin event anywhere in the chain**.

Mitigation (by design, both): subscribe to `SteamUser.PlayingSessionStateCallback`
ourselves via `IBotSteamClient.OnBotSteamCallbacksInit`, and keep a slow re-assert
heartbeat so any missed transition self-heals.

## Session start (ASF 7, upstream 949285ff4)

ASF now assumes Steam always sends a `PlayingSessionStateCallback` after logon:

- `Bot.PlayingBlocked` became a private `bool?` (Bot.cs:307), reset to `null` in
  `OnConnected` (Bot.cs:2839). `IsPlayingPossible` is now `(PlayingBlocked == false) &&
  !LibraryLocked` (Bot.cs:142), so it reads **false from connect until that first
  callback arrives**. Our writes gate on it, so nothing lands before it.
- Because `null` never equals the callback's value, the first callback of every session
  always runs `CheckOccupationStatus()`. When farming does not resume, that clears the
  session through `ResetGamesPlayed()` with no plugin event (the uncovered transition above).
- Our own callback subscription drops repeats of the last-seen blocked flag (Steam echoes
  the callback for our own writes). That memory is forgotten in `OnBotDisconnected`, so
  the first callback of each session counts as a transition and re-asserts our batch
  after ASF's clear. If ASF ever reverts this assumption, the extra re-assert is harmless.

## Why not the obvious APIs

- `ArchiHandler.PlayGames` is `internal` (ArchiHandler.cs:959); `InternalsVisibleTo`
  covers only official plugins (AssemblyInfo.cs:32-45). Not reachable, and reflection is
  the fragility we refuse.
- `Bot.Actions.Play()` (`Steam/Interaction/Actions.cs:337`) force-calls
  `CardsFarmer.Pause(true)` — a **permanent** pause (only `!resume`/restart undoes it).
  That is `!play` command semantics and would break farm-cards-first priority. FORBIDDEN
  (CLAUDE.md tattoo 1).
- `BotConfig.GamesPlayedWhileIdle` is `{ get; init; }` — not runtime-mutable.

The sanctioned door: `IBotSteamClient.OnBotSteamHandlersInit` registers our own
`ClientMsgHandler` on the bot's `SteamClient`; from it we send `CMsgClientGamesPlayed`
ourselves and reach `SteamUnifiedMessages` for owned-games queries.

## PlayGames wire behavior we replicate (assertion A4)

From `ArchiHandler.PlayGames` (ArchiHandler.cs:959):

1. Message: `ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayedWithDataBlob, SteamKitProtobuf.Model)`
   with `client_os_type = unchecked((uint) Bot.OSType)`. The model argument arrived with
   SteamKit2 4.0 (upstream db1d2d240): it selects the compile-time protobuf model, the
   trimming-safe path. ASF never builds a message without it, so neither do we (pregate
   `check_no_trim_risky_reflection`).
2. Custom display name workaround: first `Send` an **empty** games-played message, wait
   `Bot.CallbackSleep`, then add the name entry as a shortcut GameID
   (`AppType = Shortcut, ModID = uint.MaxValue`, `game_extra_info = name`) — Steam
   displays the custom name reliably only on a clean non-playing session.
3. Dedupe appids, skip `gameID == 0`.
4. Cap: at `MaxGamesPlayedConcurrently` (32, ArchiHandler.cs:56 — assertion A3) entries,
   evict the custom-name slot to make room (name costs one of the 32; hence "31 + name").
5. Single `Client.Send(request)` at the end.

Games not owned by the account: Steam may skip or reject them — selection must only ever
emit owned appids (guaranteed: our source is the account's own owned-games response).

## Owned games + playtime

ASF's public `ArchiHandler.GetOwnedGames(steamID)` (ArchiHandler.cs:343) uses unified
`Player.GetOwnedGames` but flattens to `Dictionary<appid, name>` — **playtime is dropped**
(line 374). We issue the same unified request ourselves (via
`Client.GetHandler<SteamUnifiedMessages>()`) and read `playtime_forever` (minutes) from
the response. The generated `Player` service carries its own protobuf model, so this path
needs no model argument. Request params ASF uses (mirror them, ArchiHandler.cs:356-362):
`include_appinfo, include_free_sub, include_played_free_games, skip_unvetted_apps=false`.

Caveats: never-touched free games may be absent from the response (same universe
VaporChill saw); `playtime_forever` lags real time by up to ~30 min — see the local
accrual credit + quarantine anomaly guard in docs/architecture.md.

## Public surface we rely on

| Member | Declaration | Visibility |
|---|---|---|
| `Bot.IsPlayingPossible` | Bot.cs:142 | public, `[PublicAPI]` (`(PlayingBlocked == false) && !LibraryLocked`; false until the session's first playing-state callback) |
| `CardsFarmer.NowFarming` | CardsFarmer.cs:148 | public, `[PublicAPI]` |
| `CardsFarmer.Paused` | CardsFarmer.cs:154 | public, `[PublicAPI]` |
| `Bot.CardsFarmer`, `Bot.ArchiLogger`, `Bot.BotName`, `Bot.GetFilePath` | Bot.cs | public (`GetFilePath` takes `EBotFileType` since ASF 7) |
| Plugin interfaces | `Plugins/Interfaces/*.cs` | all `[PublicAPI]`; since ASF 7 every callback takes a trailing `CancellationToken`, `IBotCommand2` is `IBotCommand`, and `EAccess` is `EBotUserAccess` |

Note: `Bot.PlayingWasBlocked` is **internal** — we cannot read it; we implement our own
post-block debounce instead of reusing ASF's.

## Re-pin protocol (when the pregate check fires on an ASF bump)

Early warning: `.github/workflows/upstream-canary.yml` runs daily. When a stable ASF release
newer than the pin exists, it runs the full gate against that release in a scratch checkout
and commits nothing. A red canary means start here. A re-pin moves the submodule commit AND
the `branch =` label in `.gitmodules` together; the label alone means nothing.

1. `git -C ArchiSteamFarm diff <old-tag> <new-tag> -- <cited file>` for the failing assertion.
2. Understand the upstream change; adapt our code (handler/orchestrator) first.
3. Update the assertion or A4 hash in the same commit; the commit message names the
   upstream change. Update this file if the fact itself changed.
