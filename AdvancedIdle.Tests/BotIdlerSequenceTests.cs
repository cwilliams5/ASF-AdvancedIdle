using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AdvancedIdle;
using AdvancedIdle.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdvancedIdle.Tests;

/// <summary>
///     Event sequences from docs/upstream-notes.md replayed against the orchestrator through its
///     seams (fake clock, fake Steam, fake bot state) - no timers, Pump driven directly.
/// </summary>
#pragma warning disable CA1812 // instantiated by MSTest via [assembly: DiscoverInternals]
[TestClass]
internal sealed class BotIdlerSequenceTests {
	[TestMethod]
	public async Task FullLifecycle() {
		FakeClock clock = new() { UtcNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
		FakeState state = new() { Connected = true, Farming = false, FarmerPaused = false, PlayingPossible = true };

		FakeSteam steam = new() {
			Library = [
				new GameSnapshot(1, "a", 0),
				new GameSnapshot(2, "b", 10),
				new GameSnapshot(3, "c", 20),
				new GameSnapshot(4, "d", 30),
				new GameSnapshot(5, "e", 40)
			]
		};

		IdleConfig config = IdleConfig.Default with { Enabled = true, BatchSize = 3, RotationMinutes = 60 };
		using BotIdler idler = new(config, state, steam, new MemoryStore(), new ListLog(), clock, startHeartbeat: false);

		// Went idle (farming finished) -> first rotation asserts the three lowest.
		await idler.Pump("farming finished").ConfigureAwait(false);
		Assert.AreEqual(1, steam.Sends.Count);
		CollectionAssert.AreEqual(new[] { 1u, 2u, 3u }, steam.Sends[0].AppIds);

		// Farming starts -> stand down, no send.
		state.Farming = true;
		await idler.Pump("farming started").ConfigureAwait(false);
		Assert.AreEqual(1, steam.Sends.Count);

		// Farming ends 1 minute later: a transition FORCES the re-assert - ASF just overwrote the
		// session with its own idle write, so waiting for rotation means up to a window of the
		// wrong games (witnessed live: the static GPWI list held the session for 5 minutes).
		state.Farming = false;
		clock.Advance(TimeSpan.FromMinutes(1));
		await idler.Pump("farming finished", forceReassert: true).ConfigureAwait(false);
		Assert.AreEqual(2, steam.Sends.Count);
		CollectionAssert.AreEqual(new[] { 1u, 2u, 3u }, steam.Sends[1].AppIds);

		// Heartbeat with HeartbeatReassert off (the default): window elapsed, nothing sent -
		// periodic re-sends are opt-in (friend-visible with a custom name; rotation is the net).
		clock.Advance(TimeSpan.FromMinutes(6));
		await idler.Pump("heartbeat").ConfigureAwait(false);
		Assert.AreEqual(2, steam.Sends.Count);

		// Past the rotation window -> new batch; local accrual credit must have lifted the idled
		// three above the untouched two even though the server (fake) never reported progress.
		clock.Advance(TimeSpan.FromMinutes(58));
		await idler.Pump("heartbeat").ConfigureAwait(false);
		Assert.AreEqual(3, steam.Sends.Count);
		CollectionAssert.AreEqual(new[] { 4u, 5u, 1u }, steam.Sends[2].AppIds);

		// Playing elsewhere -> stand down; freed 2 minutes later -> forced re-assert, no window wait.
		state.PlayingPossible = false;
		await idler.Pump("playing-session change", forceReassert: true).ConfigureAwait(false);
		Assert.AreEqual(3, steam.Sends.Count);

		state.PlayingPossible = true;
		clock.Advance(TimeSpan.FromMinutes(2));
		await idler.Pump("playing-session change", forceReassert: true).ConfigureAwait(false);
		Assert.AreEqual(4, steam.Sends.Count);
		CollectionAssert.AreEqual(new[] { 4u, 5u, 1u }, steam.Sends[3].AppIds);

		// Echo-loop floor: a forced re-assert 10s after a send is swallowed (witnessed live:
		// playing-session echoes of our own writes self-sustained a 2-second loop)...
		clock.Advance(TimeSpan.FromSeconds(10));
		await idler.Pump("account freed", forceReassert: true).ConfigureAwait(false);
		Assert.AreEqual(4, steam.Sends.Count);

		// ...but past the floor a forced re-assert goes through.
		clock.Advance(TimeSpan.FromSeconds(55));
		await idler.Pump("account freed", forceReassert: true).ConfigureAwait(false);
		Assert.AreEqual(5, steam.Sends.Count);

		// Disabled config never sends.
		using BotIdler disabled = new(IdleConfig.Default, state, steam, new MemoryStore(), new ListLog(), clock, startHeartbeat: false);
		await disabled.Pump("anything").ConfigureAwait(false);
		Assert.AreEqual(5, steam.Sends.Count);
	}

	/// <summary>
	///     INCIDENT (2026-12-16 live smoke, ASF 7.0.0.12): ASF re-runs its nothing-to-farm check in
	///     bursts (license changes), and every run clears the session via ResetGamesPlayed. A
	///     forced re-assert inside the 30s echo floor was DROPPED, so a burst whose last clear
	///     landed inside the floor left the account idling nothing until the next transition or
	///     rotation (live: 68s empty; replaying five days of real clears: ~15% of all hours). The
	///     floor must DEFER, not drop - our write has to be able to land last (CLAUDE.md tattoo 2).
	/// </summary>
	[TestMethod]
	public async Task SuppressedForcedReassertIsDeferredNotDropped() {
		(FakeClock clock, FakeState state, FakeSteam steam, BotIdler idler) = NewIdlingBot();

		using (idler) {
			// The live burst: ASF clears at +0s (we re-assert), then again at +5s and +15s.
			await idler.Pump("farming finished", forceReassert: true).ConfigureAwait(false);
			Assert.AreEqual(1, steam.Sends.Count, "first went-idle send");

			clock.Advance(TimeSpan.FromSeconds(5));
			await idler.Pump("farming finished", forceReassert: true).ConfigureAwait(false);
			clock.Advance(TimeSpan.FromSeconds(10));
			await idler.Pump("farming finished", forceReassert: true).ConfigureAwait(false);
			Assert.AreEqual(1, steam.Sends.Count, "inside the floor: still rate-limited");
			Assert.IsTrue(idler.DeferredReassertPending, "a suppressed forced re-assert must be remembered, not dropped");

			// A non-forced pump (the deferral timer, or the heartbeat) before the floor ends: wait.
			clock.Advance(TimeSpan.FromSeconds(10));
			await idler.Pump("deferred re-assert").ConfigureAwait(false);
			Assert.AreEqual(1, steam.Sends.Count);

			// Floor over: the deferred re-assert lands, after ASF's last clear.
			clock.Advance(TimeSpan.FromSeconds(6));
			await idler.Pump("deferred re-assert").ConfigureAwait(false);
			Assert.AreEqual(2, steam.Sends.Count, "deferred re-assert must land once the floor has passed");
			Assert.IsFalse(idler.DeferredReassertPending);

			// Consumed: a later non-forced pump sends nothing more.
			clock.Advance(TimeSpan.FromSeconds(40));
			await idler.Pump("heartbeat").ConfigureAwait(false);
			Assert.AreEqual(2, steam.Sends.Count);
		}

		_ = state;
	}

	/// <summary>
	///     The floor's job is breaking send-echo loops (2026-07-10: a 2-second loop), and a naive
	///     deferral would turn a broken loop into a 30-second one - friend-visible when a custom
	///     name is set. Deferred sends are capped in a row; an echo of a deferred send past the cap
	///     is dropped, and only a real (out-of-floor) transition re-arms deferral.
	/// </summary>
	[TestMethod]
	public async Task DeferralCapBreaksASelfSustainingEchoLoop() {
		(FakeClock clock, _, FakeSteam steam, BotIdler idler) = NewIdlingBot();

		using (idler) {
			await idler.Pump("farming finished", forceReassert: true).ConfigureAwait(false);
			Assert.AreEqual(1, steam.Sends.Count);

			// Simulated echo path: every SEND provokes a forced pump 2s later (an echo only ever
			// follows a real send), and the deferral timer wakes the idler at the floor's end.
			int echoedSends = 0;

			for (int round = 0; round < 10; round++) {
				clock.Advance(TimeSpan.FromSeconds(2));

				if (steam.Sends.Count > echoedSends) {
					echoedSends = steam.Sends.Count;
					await idler.Pump("echo", forceReassert: true).ConfigureAwait(false);
				}

				clock.Advance(TimeSpan.FromSeconds(29));
				await idler.Pump("deferred re-assert").ConfigureAwait(false);
			}

			Assert.AreEqual((int) (1 + BotIdler.MaxConsecutiveDeferredReasserts), steam.Sends.Count, "the loop must die after the deferral cap");
			Assert.IsFalse(idler.DeferredReassertPending);

			// A real transition outside the floor sends normally and re-arms deferral.
			clock.Advance(TimeSpan.FromMinutes(5));
			await idler.Pump("farming finished", forceReassert: true).ConfigureAwait(false);
			Assert.AreEqual((int) (2 + BotIdler.MaxConsecutiveDeferredReasserts), steam.Sends.Count);

			clock.Advance(TimeSpan.FromSeconds(5));
			await idler.Pump("farming finished", forceReassert: true).ConfigureAwait(false);
			Assert.IsTrue(idler.DeferredReassertPending, "a normal send resets the deferral streak");
		}
	}

	/// <summary>
	///     INCIDENT (2026-12-16 smoke, config reload on ASF 7.0.0.12): ASF restarts the bot on a
	///     bot-config edit and the plugin rebuilds its idler with an empty library. Steam left
	///     the owned-games request unanswered for ~60s twice in a row right after that restart,
	///     so the account idled NOTHING for ~2.5 minutes. The previous idler's snapshot is
	///     carried into the rebuilt one: it idles immediately and refreshes at the next
	///     rotation, staying off Steam during that slow window.
	/// </summary>
	[TestMethod]
	public async Task RebuiltIdlerIdlesFromCarriedSnapshotWithoutFetching() {
		(FakeClock clock, FakeState state, FakeSteam steam, BotIdler first) = NewIdlingBot();
		LibrarySnapshot? carried;

		using (first) {
			await first.Pump("farming finished", forceReassert: true).ConfigureAwait(false);
			Assert.AreEqual(1, steam.FetchCount);
			carried = first.CurrentLibrary;
		}

		Assert.IsNotNull(carried, "an idler that has fetched must be able to hand its snapshot on");

		// Config reload: a new idler on the same bot, while Steam fails every owned-games request.
		clock.Advance(TimeSpan.FromMinutes(12));
		FakeSteam slowSteam = new() { Library = steam.Library, FailFetches = true };
		IdleConfig config = IdleConfig.Default with { Enabled = true, BatchSize = 2, RotationMinutes = 60 };

		using BotIdler rebuilt = new(config, state, slowSteam, new MemoryStore(), new ListLog(), clock, startHeartbeat: false, carriedLibrary: carried);

		await rebuilt.Pump("account freed", forceReassert: true).ConfigureAwait(false);
		Assert.AreEqual(1, slowSteam.Sends.Count, "the rebuilt idler must idle at once from the carried snapshot");
		Assert.AreEqual(0, slowSteam.FetchCount, "and must not hit Steam in its post-restart slow window");

		// The next rotation refreshes from Steam as usual.
		clock.Advance(TimeSpan.FromMinutes(61));
		await rebuilt.Pump("heartbeat").ConfigureAwait(false);
		Assert.AreEqual(1, slowSteam.FetchCount, "the carried snapshot is used once, then rotations fetch again");
	}

	/// <summary>
	///     INCIDENT (2026-12-16, 3-hour soak of the deferral fix): ASF announces ONE clear with two
	///     plugin events (OnFarmingFinished runs OnFarmingStopped first), so every clear cost two
	///     sends - the second one deferred 31s later - doubling friend-visible stop/start flicker
	///     with a custom name. Upstream A1: ASF's games-played write completes BEFORE a farming
	///     event fires. A send that started after the event therefore already landed after the
	///     write; a later event from the same clear is covered. A genuinely new clear fires after
	///     our send, so it still defers.
	/// </summary>
	[TestMethod]
	public async Task OneAsfClearReportedByTwoFarmingEventsCostsOneSend() {
		(FakeClock clock, _, FakeSteam steam, BotIdler idler) = NewIdlingBot();

		using (idler) {
			await idler.Pump("farming finished", forceReassert: true).ConfigureAwait(false);
			Assert.AreEqual(1, steam.Sends.Count);

			// One ASF clear at T, reported as "farming stopped" then "farming finished"; both
			// pumps run 3s later (PostTransitionDelayMs).
			clock.Advance(TimeSpan.FromMinutes(10));
			DateTime clearedAt = clock.UtcNow;
			clock.Advance(TimeSpan.FromSeconds(3));
			await idler.Pump("farming stopped", forceReassert: true, asfWroteBeforeUtc: clearedAt).ConfigureAwait(false);
			await idler.Pump("farming finished", forceReassert: true, asfWroteBeforeUtc: clearedAt).ConfigureAwait(false);
			Assert.AreEqual(2, steam.Sends.Count, "one clear, one re-assert");
			Assert.IsFalse(idler.DeferredReassertPending, "the second event of the same clear is already covered");

			// A NEW clear 10s later fired after our send: not covered, so it still defers.
			clock.Advance(TimeSpan.FromSeconds(7));
			DateTime secondClear = clock.UtcNow;
			clock.Advance(TimeSpan.FromSeconds(3));
			await idler.Pump("farming finished", forceReassert: true, asfWroteBeforeUtc: secondClear).ConfigureAwait(false);
			Assert.IsTrue(idler.DeferredReassertPending, "a clear after our send must still be answered");
		}
	}

	[TestMethod]
	public async Task StandingDownCancelsAPendingDeferral() {
		(FakeClock clock, FakeState state, FakeSteam steam, BotIdler idler) = NewIdlingBot();

		using (idler) {
			await idler.Pump("farming finished", forceReassert: true).ConfigureAwait(false);
			clock.Advance(TimeSpan.FromSeconds(5));
			await idler.Pump("farming finished", forceReassert: true).ConfigureAwait(false);
			Assert.IsTrue(idler.DeferredReassertPending);

			// Farming starts before the deferral fires: card farming has absolute priority.
			state.Farming = true;
			clock.Advance(TimeSpan.FromSeconds(30));
			await idler.Pump("deferred re-assert").ConfigureAwait(false);
			Assert.AreEqual(1, steam.Sends.Count, "never paint over the farmer");
			Assert.IsFalse(idler.DeferredReassertPending);
		}
	}

	private static (FakeClock Clock, FakeState State, FakeSteam Steam, BotIdler Idler) NewIdlingBot() {
		FakeClock clock = new() { UtcNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
		FakeState state = new() { Connected = true, Farming = false, FarmerPaused = false, PlayingPossible = true };
		FakeSteam steam = new() { Library = [new GameSnapshot(1, "a", 0), new GameSnapshot(2, "b", 10), new GameSnapshot(3, "c", 20)] };
		IdleConfig config = IdleConfig.Default with { Enabled = true, BatchSize = 2, RotationMinutes = 60 };

		return (clock, state, steam, new BotIdler(config, state, steam, new MemoryStore(), new ListLog(), clock, startHeartbeat: false));
	}

	private sealed class FakeClock : IIdleClock {
		public DateTime UtcNow { get; set; }

		public void Advance(TimeSpan delta) => UtcNow += delta;
	}

	private sealed class FakeState : IBotStateView {
		public bool Connected { get; set; }
		public bool Farming { get; set; }
		public bool FarmerPaused { get; set; }
		public bool PlayingPossible { get; set; }
	}

	private sealed class FakeSteam : IIdleSteamActions {
		public IReadOnlyList<GameSnapshot> Library { get; set; } = [];
		public List<(uint[] AppIds, string? Name)> Sends { get; } = [];

		public Task PlayGames(IReadOnlyCollection<uint> appIDs, string? gameName) {
			Sends.Add((appIDs.ToArray(), gameName));

			return Task.CompletedTask;
		}

		public int FetchCount { get; private set; }
		public bool FailFetches { get; set; }

		public Task<IReadOnlyList<GameSnapshot>?> FetchOwnedGames() {
			FetchCount++;

			return Task.FromResult<IReadOnlyList<GameSnapshot>?>(FailFetches ? null : Library);
		}
	}

	private sealed class MemoryStore : IStateStore {
		private PersistedState State = new();

		public PersistedState Load() => State;

		public void Save(PersistedState state) => State = state;
	}

	private sealed class ListLog : IIdleLog {
		public List<string> Lines { get; } = [];

		public void Info(string message) => Lines.Add($"I {message}");

		public void Warn(string message) => Lines.Add($"W {message}");
	}
}
