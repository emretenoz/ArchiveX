namespace ArchiveX.Application.Sync;

/// <summary>What one field of one record needs, decided without clocks (ADR-121).</summary>
public enum FieldOutcome
{
    /// <summary>Local and incoming values are equal.</summary>
    Same = 0,

    /// <summary>The local value is one this catalog already agreed on and the incoming one is new: take it (provably no local edit is lost).</summary>
    TakeIncoming = 1,

    /// <summary>The incoming value is one this catalog already agreed on: the local value is newer, keep it.</summary>
    KeepLocal = 2,

    /// <summary>Both sides changed a set; an element-wise merge against a common ancestor loses nothing (each element is binary).</summary>
    Merge = 3,

    /// <summary>Both sides changed the value (or no common base is known): the user decides.</summary>
    Conflict = 4,
}

/// <summary>
/// Three-way comparison of a field: the local value, the incoming value and the known bases — the value this catalog last agreed on
/// (<c>localBase</c>) and the value the exporting device last agreed on (<c>incomingBase</c>). A side whose value is a known base is
/// unchanged since an agreement; the other side then wins. When both or neither are known bases, the result is a conflict: never a
/// guess, never "newest timestamp wins".
/// </summary>
public static class ThreeWay
{
    public static FieldOutcome Scalar(string local, string incoming, string? localBase, string? incomingBase) =>
        Scalar(local, incoming, localBase, incomingBase, default);

    public static FieldOutcome Scalar(string local, string incoming, string? localBase, string? incomingBase, AgreementHints hints)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(incoming);
        if (string.Equals(local, incoming, StringComparison.Ordinal))
        {
            return FieldOutcome.Same;
        }

        var localKnown = Eq(local, localBase) || Eq(local, incomingBase);
        var incomingKnown = Eq(incoming, localBase) || Eq(incoming, incomingBase);
        return (localKnown, incomingKnown) switch
        {
            (true, false) => FieldOutcome.TakeIncoming,
            (false, true) => FieldOutcome.KeepLocal,
            (true, true) => hints.Decide(Eq(local, localBase), Eq(local, incomingBase), Eq(incoming, localBase), Eq(incoming, incomingBase)),
            _ => FieldOutcome.Conflict,
        };
    }

    /// <summary>
    /// Sets (tags, collection memberships) restricted to the package's universe. <paramref name="ancestor"/> is a base known to be a
    /// common ancestor of both sides; with it, a conflicting set is merged element by element.
    /// </summary>
    public static FieldOutcome Set(IReadOnlySet<Guid> local, IReadOnlySet<Guid> incoming, IReadOnlySet<Guid>? localBase, IReadOnlySet<Guid>? incomingBase, IReadOnlySet<Guid>? ancestor) =>
        Set(local, incoming, localBase, incomingBase, ancestor, default);

    public static FieldOutcome Set(IReadOnlySet<Guid> local, IReadOnlySet<Guid> incoming, IReadOnlySet<Guid>? localBase, IReadOnlySet<Guid>? incomingBase, IReadOnlySet<Guid>? ancestor, AgreementHints hints)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(incoming);
        if (local.SetEquals(incoming))
        {
            return FieldOutcome.Same;
        }

        var localKnown = SetEq(local, localBase) || SetEq(local, incomingBase);
        var incomingKnown = SetEq(incoming, localBase) || SetEq(incoming, incomingBase);
        return (localKnown, incomingKnown) switch
        {
            (true, false) => FieldOutcome.TakeIncoming,
            (false, true) => FieldOutcome.KeepLocal,
            (true, true) when hints.Decide(SetEq(local, localBase), SetEq(local, incomingBase), SetEq(incoming, localBase), SetEq(incoming, incomingBase)) is var d && d != FieldOutcome.Conflict => d,
            _ when ancestor is not null => FieldOutcome.Merge,
            _ => FieldOutcome.Conflict,
        };
    }

    /// <summary>Element-wise three-way merge: an element keeps the local state where local changed it, else takes the incoming state.</summary>
    public static SortedSet<Guid> MergeSets(IReadOnlySet<Guid> local, IReadOnlySet<Guid> incoming, IReadOnlySet<Guid> ancestor)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(ancestor);
        var result = new SortedSet<Guid>();
        foreach (var e in local.Concat(incoming).Concat(ancestor).Distinct())
        {
            var inLocal = local.Contains(e);
            var keep = inLocal != ancestor.Contains(e) ? inLocal : incoming.Contains(e);
            if (keep)
            {
                result.Add(e);
            }
        }

        return result;
    }

    private static bool Eq(string value, string? candidate) => candidate is not null && string.Equals(value, candidate, StringComparison.Ordinal);

    private static bool SetEq(IReadOnlySet<Guid> value, IReadOnlySet<Guid>? candidate) => candidate is not null && value.SetEquals(candidate);
}

/// <summary>
/// What the two sides know about each other's agreements (ADR-121), used only when both values are known bases — each side is
/// unchanged since <i>an</i> agreement, but they agreed with different devices. Per item, each catalog keeps the newest package
/// sequence it has incorporated from every device ("seen"); packages carry the exporter's map.
/// </summary>
public readonly record struct AgreementHints(
    bool IncomingBaseCameFromUs,
    bool LocalBaseCameFromExporter,
    bool WeIncorporatedIncomingBase,
    bool ExporterIncorporatedLocalBase)
{
    internal FieldOutcome Decide(bool localIsLocalBase, bool localIsIncomingBase, bool incomingIsLocalBase, bool incomingIsIncomingBase)
    {
        // The exporter took our current value and has moved on since: its value is newer.
        if (IncomingBaseCameFromUs && localIsIncomingBase)
        {
            return FieldOutcome.TakeIncoming;
        }

        // The incoming value is exactly what this exporter sent us before; we changed it since.
        if (LocalBaseCameFromExporter && incomingIsLocalBase)
        {
            return FieldOutcome.KeepLocal;
        }

        // The exporter is unchanged since an agreement this catalog has already incorporated (and moved past).
        if (WeIncorporatedIncomingBase && incomingIsIncomingBase)
        {
            return FieldOutcome.KeepLocal;
        }

        // This catalog is unchanged since an agreement the exporter has already incorporated.
        if (ExporterIncorporatedLocalBase && localIsLocalBase)
        {
            return FieldOutcome.TakeIncoming;
        }

        return FieldOutcome.Conflict;
    }
}
