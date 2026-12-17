using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdvancedIdle.Core;

namespace AdvancedIdle;

/// <summary>
///     Per-bot orchestrator: thin shell around the pure core (CLAUDE.md tattoo 3). All entry
///     points funnel into <see cref="Pump" /> under one semaphore; every send re-checks the guards
///     immediately before sending, and every send is idempotent (tattoo 2). One heartbeat timer
///     covers rotation, re-assertion, and self-healing after missed transitions.
/// </summary>
public sealed class BotIdler : IDisposable {
	private const uint HeartbeatMinutes = 5;
	private const uint ReassertMinutes = 5;
	private const double CompletedRotationFraction = 0.9;

	/// <summary>Defense-in-depth against send-echo feedback (witnessed 2026-07-10: unfiltered playing-session echoes produced a 2-second re-assert loop). Even if a new echo path appears, forced sends cannot exceed one per this floor.</summary>
	private const uint MinSecondsBetweenForcedSends = 30;

	/// <summary>
	///     A forced re-assert inside the floor is DEFERRED to the floor's end, not dropped: ASF clears
	///     the session in bursts, and a dropped re-assert after its last clear left the account
	///     idling nothing until the next transition or rotation (2026-12-16 smoke). Deferred sends
	///     are capped in a row so the floor still BREAKS an echo loop instead of pacing it; a
	///     normal (in-window) send resets the streak.
	/// </summary>
	internal const uint MaxConsecutiveDeferredReasserts = 3;

	// int-ms + token: the exact Task.Delay overload ASF itself calls, so it survives host trimming.
	private const int FetchTimeoutMs = 90_000;

	private readonly IIdleClock Clock;
	private readonly IdleConfig Config;
	private readonly IIdleLog Log;
	private readonly IIdleSteamActions Steam;
	private readonly IBotStateView State;
	private readonly IStateStore Store;
	private readonly SemaphoreSlim Sync = new(1, 1);
	private readonly Timer? Heartbeat;
	private readonly Timer? DeferredReassertTimer;

	private bool AssertActive;
	private DateTime BatchAssertedUtc = DateTime.MinValue;
	private IReadOnlyList<uint> CurrentBatch = [];
	private DateTime CreditStartUtc = DateTime.MinValue;
	private uint ConsecutiveDeferredSends;
	private string? DeferredReason;
	private bool Disposed;
	private DateTime LastSendUtc = DateTime.MinValue;
	private IReadOnlyDictionary<uint, AccrualEntry> Ledger;
	private IReadOnlyList<GameSnapshot> Library = [];
	private Dictionary<uint, ObservationState> Observations;
	private HashSet<uint> Quarantined;
	private DateTime SnapshotUtc = DateTime.MinValue;
	private uint TenureCreditedMinutes;
	private bool UseCarriedLibraryOnce;

	public BotIdler(IdleConfig config, IBotStateView state, IIdleSteamActions steam, IStateStore store, IIdleLog log, IIdleClock clock, bool startHeartbeat = true, LibrarySnapshot? carriedLibrary = null) {
		Config = config ?? throw new ArgumentNullException(nameof(config));
		State = state ?? throw new ArgumentNullException(nameof(state));
		Steam = steam ?? throw new ArgumentNullException(nameof(steam));
		Store = store ?? throw new ArgumentNullException(nameof(store));
		Log = log ?? throw new ArgumentNullException(nameof(log));
		Clock = clock ?? throw new ArgumentNullException(nameof(clock));

		PersistedState persisted;

		try {
			persisted = store.Load();
		} catch (Exception e) {
			// A member missing from the trimmed host throws at JIT time, INSIDE the callee but
			// before its own try/catch exists - only this call site can catch it (live smoke:
			// a JIT-failed Load() escaped and killed the whole idler). Persistence loss must
			// never cost the feature.
			log.Warn($"state load failed hard, starting fresh: {e}");
			persisted = new PersistedState();
		}

		Quarantined = persisted.Quarantined;
		Observations = persisted.Observations;
		Ledger = persisted.Ledger;

		// Config reload: start from the previous idler's snapshot instead of an empty library.
		if (carriedLibrary is { Games.Count: > 0 }) {
			Library = carriedLibrary.Games;
			SnapshotUtc = carriedLibrary.TakenUtc;
			UseCarriedLibraryOnce = true;
		}

		if (startHeartbeat) {
			Heartbeat = new Timer(_ => _ = Pump("heartbeat"), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(HeartbeatMinutes));

			// One-shot, armed by ArmDeferredReassert. Same constructor and Change overloads ASF uses.
			DeferredReassertTimer = new Timer(_ => _ = Pump("deferred re-assert"), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
		}
	}

	public void Dispose() {
		if (Disposed) {
			return;
		}

		Disposed = true;
		Heartbeat?.Dispose();
		DeferredReassertTimer?.Dispose();
		Sync.Dispose();
	}

	public string DescribeStatus() {
		DateTime now = Clock.UtcNow;
		IdleDecision decision = Decide();
		double nextRotationMinutes = (CurrentBatch.Count > 0) && (BatchAssertedUtc > DateTime.MinValue) ? Math.Max(0, Config.RotationMinutes - (now - BatchAssertedUtc).TotalMinutes) : 0;
		double snapshotAgeMinutes = SnapshotUtc > DateTime.MinValue ? (now - SnapshotUtc).TotalMinutes : -1;

		return $"state={decision} batch={CurrentBatch.Count} [{string.Join(",", CurrentBatch.Take(8))}{(CurrentBatch.Count > 8 ? ",..." : "")}] nextRotationIn={nextRotationMinutes:F0}m snapshotAge={snapshotAgeMinutes:F0}m library={Library.Count} quarantined={Quarantined.Count} blacklist={Config.Blacklist.Count}";
	}

	internal bool DeferredReassertPending => DeferredReason != null;

	/// <summary>The last successful owned-games fetch, for the idler that replaces this one on a config reload.</summary>
	public LibrarySnapshot? CurrentLibrary => Library.Count > 0 ? new LibrarySnapshot(Library, SnapshotUtc) : null;

	public IReadOnlyCollection<uint> QuarantinedAppIds => Quarantined.OrderBy(static appID => appID).ToArray();

	public async Task ForceRotation() {
		await Sync.WaitAsync().ConfigureAwait(false);

		try {
			BatchAssertedUtc = DateTime.MinValue;
		} finally {
			Sync.Release();
		}

		await Pump("forced rotation").ConfigureAwait(false);
	}

	public async Task<int> Unquarantine(IReadOnlyCollection<uint> appIDs) {
		ArgumentNullException.ThrowIfNull(appIDs);

		await Sync.WaitAsync().ConfigureAwait(false);

		try {
			int removed = appIDs.Count(appID => Quarantined.Remove(appID));

			if (removed > 0) {
				Persist();
			}

			return removed;
		} finally {
			Sync.Release();
		}
	}

	/// <summary>
	///     The single mover. Safe to call from any event, any time, any number of times.
	///     <paramref name="forceReassert" /> is passed by transition triggers (farming stopped,
	///     account freed, logon): ASF's own ResetGamesPlayed has just overwritten the session
	///     (live smoke: their GamesPlayedWhileIdle held for 5 minutes until the heartbeat), so
	///     the re-assert must not wait for the heartbeat window.
	///     <paramref name="asfWroteBeforeUtc" /> is passed only by farming events: the moment the
	///     event fired, before which ASF's own write is known to have completed (upstream A1).
	/// </summary>
	public async Task Pump(string reason, bool forceReassert = false, DateTime? asfWroteBeforeUtc = null) {

		if (Disposed) {
			return;
		}

		await Sync.WaitAsync().ConfigureAwait(false);

		try {
			if (Disposed) {
				return;
			}

			DateTime now = Clock.UtcNow;
			IdleDecision decision = Decide();

			if (decision != IdleDecision.Idle) {
				// Moot once we stand down: the transition back to idle forces its own re-assert.
				DeferredReason = null;

				if (AssertActive) {
					SettleCredit(now);
					AssertActive = false;
					Log.Info($"standing down ({decision}, trigger: {reason})");
				}

				return;
			}

			bool rotationDue = (CurrentBatch.Count == 0) || (BatchAssertedUtc == DateTime.MinValue) || ((now - BatchAssertedUtc).TotalMinutes >= Config.RotationMinutes);

			if (rotationDue) {
				await Rotate(now, reason).ConfigureAwait(false);

				return;
			}

			if (AssertActive) {
				SettleCredit(now);
			}

			// Re-assert: one cheap idempotent re-send of the UNCHANGED batch (selection happens
			// only at rotation). Forced on transitions (ASF wrote over us; load-bearing). The
			// periodic heartbeat variant is opt-in (config rationale in Core/Config.cs) - the
			// timer itself always runs, since it drives rotation timing. Forced sends respect
			// the echo-loop floor.
			bool heartbeatWindowElapsed = Config.HeartbeatReassert && ((now - LastSendUtc).TotalMinutes >= ReassertMinutes);
			bool floorElapsed = (now - LastSendUtc).TotalSeconds >= MinSecondsBetweenForcedSends;

			// Upstream A1: for farming events, ASF's games-played write completes BEFORE the event
			// fires. A send that began after the event therefore already landed after that write,
			// so a second event from the same clear (OnFarmingFinished runs OnFarmingStopped first)
			// needs no re-assert: answering it doubled friend-visible stop/start flicker (2026-12-16).
			bool coveredBySend = asfWroteBeforeUtc.HasValue && (LastSendUtc >= asfWroteBeforeUtc.Value);
			bool forced = forceReassert && !coveredBySend;
			bool forcedOutsideFloor = forced && floorElapsed;
			bool deferredDue = (DeferredReason != null) && floorElapsed;

			if (CurrentBatch.Count == 0) {
				return;
			}

			if (heartbeatWindowElapsed || forcedOutsideFloor) {
				await Send(now, $"re-assert same batch ({reason})").ConfigureAwait(false);
			} else if (deferredDue) {
				string deferredFor = DeferredReason ?? reason;
				await Send(now, $"deferred re-assert ({deferredFor})", true).ConfigureAwait(false);
			} else if (forced) {
				ArmDeferredReassert(now, reason);
			}
		} catch (Exception e) {
			// Timer callbacks discard this task - without this catch, a throw anywhere in the
			// pump would be completely invisible (no log, no crash) and unfixable from the field.
			// Silence is not success.
			Log.Warn($"pump crashed ({reason}): {e}");
		} finally {
			Sync.Release();
		}
	}

	private IdleDecision Decide() => IdlePolicy.Decide(new BotSituation(Config.Enabled, State.Connected, State.Farming, State.FarmerPaused, State.PlayingPossible, Config.IdleWhileFarmerPaused));

	private async Task Rotate(DateTime now, string reason) {
		// Close out the outgoing batch: settle credit, award completed rotations.
		if (AssertActive) {
			SettleCredit(now);
			AssertActive = false;
		}

		if ((CurrentBatch.Count > 0) && (TenureCreditedMinutes >= CompletedRotationFraction * Config.RotationMinutes)) {
			foreach (uint appID in CurrentBatch) {
				if (Observations.TryGetValue(appID, out ObservationState? observed)) {
					Observations[appID] = observed with { CompletedRotations = observed.CompletedRotations + 1 };
				}
			}
		}

		TenureCreditedMinutes = 0;

		if (UseCarriedLibraryOnce) {
			// First rotation after a config reload: the bot was just restarted, and Steam has
			// been seen leaving owned-games requests unanswered for minutes right after that
			// (2026-12-16 smoke). Idle now from the carried snapshot; the next rotation fetches.
			UseCarriedLibraryOnce = false;
			Log.Info($"using the library snapshot carried over from before the reload ({(now - SnapshotUtc).TotalMinutes:F0}m old); next refresh at the next rotation");
		} else {
			await RefreshLibrary(now).ConfigureAwait(false);
		}

		if (Library.Count == 0) {
			Log.Warn("no library snapshot yet, nothing to idle");

			return;
		}

		if (Config.QuarantineEnabled) {
			EvaluateQuarantine(now);
		}

		IReadOnlyList<uint> batch = Selection.SelectBatch(Library, Config, Quarantined, Ledger);

		if (batch.Count == 0) {
			Log.Warn("selection produced an empty batch (library filtered away entirely?)");

			return;
		}

		CurrentBatch = batch;
		BatchAssertedUtc = now;

		Dictionary<uint, uint> reported = BuildReported();

		foreach (uint appID in batch) {
			if (!Observations.ContainsKey(appID)) {
				Observations[appID] = new ObservationState(reported.GetValueOrDefault(appID), 0, 0, now);
			}
		}

		await Send(now, $"rotation ({reason})").ConfigureAwait(false);
		Persist();
	}

	/// <summary>Fresh snapshot; on failure keep the stale one (selection tolerates, retry next pump).</summary>
	private async Task RefreshLibrary(DateTime now) {
		// Bounded wait: SteamKit jobs can heartbeat-extend indefinitely, and an unbounded await
		// here would hold the pump semaphore (and thus all idling) hostage to one flaky call.
		// The timer is cancelled once the race settles, so a fast fetch leaves no 90s timer behind.
		Task<IReadOnlyList<GameSnapshot>?> fetchTask = Steam.FetchOwnedGames();
		Task finished;

		using (CancellationTokenSource timeoutCancellation = new()) {
			finished = await Task.WhenAny(fetchTask, Task.Delay(FetchTimeoutMs, timeoutCancellation.Token)).ConfigureAwait(false);
			await timeoutCancellation.CancelAsync().ConfigureAwait(false);
		}

		IReadOnlyList<GameSnapshot>? fetched = finished == fetchTask ? await fetchTask.ConfigureAwait(false) : null;

		if (fetched is { Count: > 0 }) {
			Library = fetched;
			SnapshotUtc = now;
			Ledger = Accrual.Reconcile(Ledger, BuildReported());
		} else {
			// The handler logs the underlying reason (exception or EResult) itself.
			Log.Warn(finished == fetchTask ? "owned-games fetch failed, using previous snapshot" : "owned-games fetch timed out, using previous snapshot");
		}
	}

	/// <summary>A forced re-assert landed inside the echo floor: remember it and wake at the floor's end. Coalesces - one pending deferral covers a whole burst.</summary>
	private void ArmDeferredReassert(DateTime now, string reason) {
		if (DeferredReason != null) {
			return;
		}

		if (ConsecutiveDeferredSends >= MaxConsecutiveDeferredReasserts) {
			// Every recent send was itself deferred and each provoked another forced pump: that
			// is the signature of an echo loop, so let the floor break it.
			Log.Warn($"forced re-assert dropped: {ConsecutiveDeferredSends} deferred re-asserts in a row ({reason}) - echo-loop guard; the next real transition re-asserts");

			return;
		}

		DeferredReason = reason;

		TimeSpan wait = (LastSendUtc + TimeSpan.FromSeconds(MinSecondsBetweenForcedSends)) - now;
		DeferredReassertTimer?.Change(wait > TimeSpan.Zero ? wait + TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
	}

	private async Task Send(DateTime now, string reason, bool deferred = false) {
		await Steam.PlayGames(CurrentBatch, Config.CustomGameName).ConfigureAwait(false);
		LastSendUtc = now;
		DeferredReason = null;
		ConsecutiveDeferredSends = deferred ? ConsecutiveDeferredSends + 1 : 0;

		if (!AssertActive) {
			AssertActive = true;
			CreditStartUtc = now;
		}

		Log.Info($"idling {CurrentBatch.Count} games: {reason}");
	}

	private void SettleCredit(DateTime now) {
		uint minutes = (uint) Math.Max(0, (now - CreditStartUtc).TotalMinutes);

		if (minutes == 0) {
			return;
		}

		Dictionary<uint, uint> reported = BuildReported();
		Ledger = Accrual.Credit(Ledger, CurrentBatch, minutes, appID => reported.GetValueOrDefault(appID));
		TenureCreditedMinutes += minutes;

		foreach (uint appID in CurrentBatch) {
			Observations[appID] = Observations.TryGetValue(appID, out ObservationState? observed)
				? observed with { CreditedIdleMinutes = observed.CreditedIdleMinutes + minutes, LastCreditUtc = now }
				: new ObservationState(reported.GetValueOrDefault(appID), minutes, 0, now);
		}

		CreditStartUtc = now;
	}

	private void EvaluateQuarantine(DateTime now) {
		Dictionary<uint, ObservedApp> observed = Observations.ToDictionary(
			static pair => pair.Key,
			pair => new ObservedApp(pair.Value.ServerMinutesAtFirstObservation, pair.Value.CreditedIdleMinutes, pair.Value.CompletedRotations, (uint) Math.Max(0, (now - pair.Value.LastCreditUtc).TotalMinutes))
		);

		QuarantineDecision decision = Quarantine.Evaluate(observed, BuildReported(), QuarantineRules.Default);

		if (decision.AnomalyDetected) {
			Log.Warn($"quarantine anomaly guard tripped: majority of {decision.EvaluatedCount} evaluated titles report zero accrual - suspecting playtime-data lag or a broken idle session, benching nothing");

			return;
		}

		if (decision.ToQuarantine.Count == 0) {
			return;
		}

		foreach (uint appID in decision.ToQuarantine) {
			Quarantined.Add(appID);
			Observations.Remove(appID);
		}

		Log.Warn($"quarantined {decision.ToQuarantine.Count} never-accruing title(s): {string.Join(",", decision.ToQuarantine)} (inspect: !aidle quarantine; undo: !aidle unquarantine)");
		Persist();
	}

	/// <summary>
	///     Dup-safe library index (keep the max playtime on duplicates). ToDictionary would throw
	///     on a duplicate appID, and nothing guarantees Steam's 30k-game response never repeats
	///     one - a wire response is not a place to assume uniqueness invariants.
	/// </summary>
	private Dictionary<uint, uint> BuildReported() {
		Dictionary<uint, uint> reported = new(Library.Count);

		foreach (GameSnapshot game in Library) {
			reported[game.AppId] = reported.TryGetValue(game.AppId, out uint existing) ? Math.Max(existing, game.PlaytimeForeverMinutes) : game.PlaytimeForeverMinutes;
		}

		return reported;
	}

	private void Persist() {
		try {
			Store.Save(new PersistedState { Quarantined = Quarantined, Observations = Observations, Ledger = new Dictionary<uint, AccrualEntry>(Ledger) });
		} catch (Exception e) {
			// Full exception, not just Message: on a trimmed host the ONLY diagnostic for a
			// missing-member failure is the stack naming the member (live smoke lesson).
			Log.Warn($"state persist failed: {e}");
		}
	}
}
