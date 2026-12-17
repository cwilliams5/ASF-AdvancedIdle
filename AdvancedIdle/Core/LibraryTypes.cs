using System;
using System.Collections.Generic;

namespace AdvancedIdle.Core;

/// <summary>One owned game as reported by Steam. Plain data; the shell fills it from the unified GetOwnedGames response.</summary>
public sealed record GameSnapshot(uint AppId, string Name, uint PlaytimeForeverMinutes);

/// <summary>A whole owned-games fetch and when it was taken - handed from an idler to its replacement on a config reload.</summary>
public sealed record LibrarySnapshot(IReadOnlyList<GameSnapshot> Games, DateTime TakenUtc);
