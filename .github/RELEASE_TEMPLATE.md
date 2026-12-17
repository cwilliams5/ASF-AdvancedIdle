### AdvancedIdle 0.2.1.0 — ASF 7 support

**Requires ASF 7.0.0.12 or later.** ASF 7 changed the plugin API (every callback gained a
`CancellationToken`, `IBotCommand2` became `IBotCommand`), so 0.1.0.0 cannot load on it,
and this release cannot load on ASF 6. On ASF 6.x, stay on 0.1.0.0. (A 0.2.0.0
prerelease was withdrawn before reaching the stable channel; 0.2.1.0 replaces it.)

AdvancedIdle idles your least-played owned games whenever the bot has nothing to
card-farm, re-picking the batch every rotation period so playtime spreads evenly across
your entire library.

**What changed**

- **Ported to ASF 7.0.0.12 (.NET 11, SteamKit2 4.0).** Every hand-verified assumption
  about ASF's idle pipeline (event ordering, the went-idle signal, the 32-game cap, the
  games-played wire format) was re-read against the new source and re-pinned.
- **Works on trimmed, OS-specific ASF builds.** Games-played messages are built with
  SteamKit2's compile-time protobuf model, exactly as ASF builds its own. The plugin
  class carries only attributes that exist on a trimmed host: a plugin that fails to
  load makes ASF exit, taking every bot down.
- **No more idle gaps after ASF's clear bursts.** ASF re-checks for cards in bursts, and
  each check clears the played-games session. A re-assert landing within 30 seconds of
  the previous one used to be dropped, which could leave the account idling nothing
  until the next transition or rotation: about 15% of all hours when replayed against
  five days of real events. It is now deferred to the end of that window instead (under
  1%). At most 3 deferred sends in a row, so the window still breaks any send-echo loop.
- **Quieter: one re-assert per clear.** ASF reports each clear with two events; the
  plugin now answers it once, so a custom game name flickers half as often for friends.
- **Config edits resume idling within seconds.** ASF restarts the bot when its config
  changes, and Steam can sit on the owned-games request for minutes right after. The
  rebuilt idler now starts from the previous library snapshot (live: 7 seconds instead
  of 2.5 minutes). Failed owned-games requests now log why and how long they took.
- **Prompt re-assert after reconnects.** ASF 7 re-checks account occupation at the start
  of every session, which can clear the session with no plugin event. The plugin now
  re-asserts on that first callback.

**Keep every plugin in its own folder.** A plugin unpacked directly into `plugins/`
makes ASF's updater treat the whole `plugins/` directory as that plugin's own, and its
next self-update deletes every other plugin. That is how a live 0.1.0.0 install went
missing for months. Use `plugins/AdvancedIdle/`, `plugins/<OtherPlugin>/` and so on.

**Known limitation:** `!pause` and `!pause~` leave the current batch playing (ASF gives
plugins no pause signal), so `!pause~` cannot free your library for family sharing. Use
`!pause` then `!reset`. Details are in the README's Known limitations.

**Install**: unpack `AdvancedIdle.zip` into your ASF `plugins/AdvancedIdle/` folder and
set `"AdvancedIdleEnabled": true` in the bot config. Built against ASF 7.0.0.12. The full
configuration reference is in the README.

**Full Changelog**: https://github.com/cwilliams5/ASF-AdvancedIdle/compare/0.1.0.0...0.2.1.0
