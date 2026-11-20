using System.Globalization;
using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Automation;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// SQLite persistence of the automation engine (schema 9, ADR-112…118). The catalog writes here are an explicit allowlist: the
/// six statements of <see cref="Apply"/> and their exact inverses in <see cref="Undo"/>, over <c>ItemTags</c>,
/// <c>CollectionItems</c> (manual collections only) and <c>LibraryItems.is_favorite</c>. Every value is a bound parameter;
/// conditions are compiled by the Phase 12 compiler (<see cref="SearchExpressionSql"/>); nothing here knows a file path.
/// </summary>
public sealed class SqliteAutomationStore : IAutomationStore
{
    /// <summary>Stored after the last batch: greater than every item id, so a completed walk is never repeated.</summary>
    internal static readonly Guid EndCursor = Guid.AllBitsSet;

    public const int MaxConflictRows = 10_000;
    public const string WatchingKey = "automation.watch.enabled";

    private const string RuleColumns = "id, name, description, is_enabled, sort_order, triggers, definition_json, version, created_utc, modified_utc, enabled_utc";

    private const string RunColumns = """
        id, mode, trigger_kind, trigger_job_id, scope_source_id, scope_import_job, rules_json, state, cursor, items_matched, changes, stale,
        satisfied, duplicates, invalid_targets, conflicts, error, revert_state, reverted, kept_changed, kept_gone, preview_run_id,
        matches_preview, job_id, created_utc, started_utc, finished_utc, reverted_utc
        """;

    private const string ScheduleColumns = "id, kind, interval_min, time_of_day, days, source_id, is_enabled, created_utc, modified_utc, last_run_utc, last_result";

    private readonly SqliteExecutor _db;
    private readonly IClock _clock;

    public SqliteAutomationStore(SqliteExecutor db, IClock clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    // ================================================================== rules

    public Task<IReadOnlyList<StoredAutomationRule>> ListRulesAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<StoredAutomationRule>>(c => ReadRules(c, null, $"SELECT {RuleColumns} FROM AutomationRules ORDER BY sort_order, id"), cancellationToken);

    public Task<StoredAutomationRule?> GetRuleAsync(Guid id, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => ReadRules(c, null, $"SELECT {RuleColumns} FROM AutomationRules WHERE id = $id", ("$id", id.ToDb())).FirstOrDefault(), cancellationToken);

    public Task<AutomationRule> SaveRuleAsync(AutomationRule rule, int? expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        rule.Validate();
        var json = AutomationJson.SerializeDefinition(rule);
        return _db.WriteAsync(
            (c, tx) =>
            {
                (string, object?)[] values =
                [
                    ("$id", rule.Id.ToDb()), ("$n", rule.Name.Trim()), ("$d", rule.Description), ("$e", rule.IsEnabled ? 1 : 0), ("$o", rule.Order),
                    ("$t", (int)rule.Triggers), ("$j", json), ("$v", rule.Version), ("$c", rule.CreatedUtc.ToDb()), ("$m", rule.ModifiedUtc.ToDb()),
                    ("$eu", rule.EnabledUtc?.ToDb()), ("$x", expectedVersion),
                ];
                if (expectedVersion is null)
                {
                    if (c.Scalar<long>(tx, "SELECT count(*) FROM AutomationRules") >= AutomationRule.MaxRules)
                    {
                        throw new CatalogConflictException($"At most {AutomationRule.MaxRules} rules can exist.");
                    }

                    try
                    {
                        c.Execute(tx, "INSERT INTO AutomationRules (" + RuleColumns + ") VALUES ($id, $n, $d, $e, $o, $t, $j, $v, $c, $m, $eu)", values);
                    }
                    catch (SqliteException ex) when (ex.IsUniqueViolation())
                    {
                        throw new CatalogConflictException("A rule with this id already exists.", ex);
                    }
                }
                else if (c.Execute(tx, """
                    UPDATE AutomationRules SET name = $n, description = $d, is_enabled = $e, triggers = $t, definition_json = $j, version = $v,
                        modified_utc = $m, enabled_utc = $eu
                    WHERE id = $id AND version = $x
                    """, values) == 0)
                {
                    throw new CatalogConflictException("The rule was changed or deleted meanwhile. Reload it and try again.");
                }

                return rule;
            },
            cancellationToken);
    }

    public Task<bool> DeleteRuleAsync(Guid id, CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => c.Execute(tx, "DELETE FROM AutomationRules WHERE id = $id", ("$id", id.ToDb())) > 0, cancellationToken);

    public Task SetRuleEnabledAsync(Guid id, bool enabled, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                // Enabling records when, so triggers never act on scans or imports that finished before (no retroactive runs).
                if (c.Execute(tx, """
                    UPDATE AutomationRules SET
                        enabled_utc = CASE WHEN $e = 1 THEN (CASE WHEN is_enabled = 1 THEN coalesce(enabled_utc, $now) ELSE $now END) ELSE NULL END,
                        is_enabled = $e
                    WHERE id = $id
                    """, ("$e", enabled ? 1 : 0), ("$now", _clock.UtcNow.ToDb()), ("$id", id.ToDb())) == 0)
                {
                    throw new CatalogNotFoundException("The rule no longer exists.");
                }
            },
            cancellationToken);

    public Task ReorderRulesAsync(IReadOnlyList<Guid> orderedIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orderedIds);
        return _db.WriteAsync(
            (c, tx) =>
            {
                for (var i = 0; i < orderedIds.Count; i++)
                {
                    c.Execute(tx, "UPDATE AutomationRules SET sort_order = $o WHERE id = $id", ("$o", i + 1), ("$id", orderedIds[i].ToDb()));
                }
            },
            cancellationToken);
    }

    private static List<StoredAutomationRule> ReadRules(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] parameters)
    {
        var list = new List<StoredAutomationRule>();
        using var command = c.Command(tx, sql, parameters);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetString(0).ToGuid();
            var name = r.GetString(1);
            var enabled = r.GetInt64(3) == 1;
            var order = (int)r.GetInt64(4);
            var version = (int)r.GetInt64(7);
            try
            {
                var rule = AutomationJson.DeserializeRule(id, name, r.GetNullableString(2), enabled, order, (int)r.GetInt64(5), r.GetString(6), version,
                    r.GetInt64(8).ToTime(), r.GetInt64(9).ToTime(), r.GetNullableInt64(10)?.ToTime());
                list.Add(new StoredAutomationRule(id, name, enabled, order, version, rule, null));
            }
            catch (FormatException ex)
            {
                list.Add(new StoredAutomationRule(id, name, enabled, order, version, null, ex.Message));
            }
        }

        return list;
    }

    // ================================================================== runs

    public Task<(AutomationRun Run, bool Created)> CreateRunAsync(NewAutomationRun run, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.Rules.Count == 0)
        {
            throw new ArgumentException("A run needs at least one rule.");
        }

        foreach (var rule in run.Rules)
        {
            rule.Validate();
        }

        var rulesJson = AutomationJson.SerializeRunRules(run.Rules);
        return _db.WriteAsync(
            (c, tx) =>
            {
                if (run.TriggerKey is { } key && ReadRuns(c, tx, $"SELECT {RunColumns} FROM AutomationRuns WHERE trigger_key = $k", ("$k", key)).FirstOrDefault() is { } existing)
                {
                    return (existing, false);
                }

                var id = Guid.CreateVersion7();
                c.Execute(tx, """
                    INSERT INTO AutomationRuns (id, mode, trigger_kind, trigger_key, trigger_job_id, scope_source_id, scope_import_job, rules_json, state, preview_run_id, created_utc)
                    VALUES ($id, $m, $t, $k, $tj, $s, $ij, $r, 0, $p, $now)
                    """,
                    ("$id", id.ToDb()), ("$m", (int)run.Mode), ("$t", (int)run.Trigger), ("$k", run.TriggerKey), ("$tj", run.TriggerJobId?.ToDb()),
                    ("$s", run.Scope.SourceId?.ToDb()), ("$ij", run.Scope.ImportJobId?.ToDb()), ("$r", rulesJson), ("$p", run.PreviewRunId?.ToDb()),
                    ("$now", _clock.UtcNow.ToDb()));
                return (ReadRuns(c, tx, $"SELECT {RunColumns} FROM AutomationRuns WHERE id = $id", ("$id", id.ToDb())).Single(), true);
            },
            cancellationToken);
    }

    public Task<AutomationRun?> GetRunAsync(Guid id, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => ReadRuns(c, null, $"SELECT {RunColumns} FROM AutomationRuns WHERE id = $id", ("$id", id.ToDb())).FirstOrDefault(), cancellationToken);

    public Task<IReadOnlyList<AutomationRun>> ListRunsAsync(int limit, Guid? before = null, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<AutomationRun>>(
            c => ReadRuns(c, null, $"SELECT {RunColumns} FROM AutomationRuns WHERE ($b IS NULL OR id < $b) ORDER BY id DESC LIMIT $n",
                ("$b", before?.ToDb()), ("$n", Math.Clamp(limit, 1, 500))),
            cancellationToken);

    public Task<IReadOnlyList<AutomationRule>> GetRunRulesAsync(Guid runId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<AutomationRule>>(
            c =>
            {
                var json = c.Scalar<string>(null, "SELECT rules_json FROM AutomationRuns WHERE id = $id", ("$id", runId.ToDb()))
                    ?? throw new CatalogNotFoundException("The run no longer exists.");
                try
                {
                    var rules = AutomationJson.DeserializeRunRules(json).ToList();
                    rules.Sort(AutomationRule.ComparePrecedence);
                    return rules;
                }
                catch (FormatException ex)
                {
                    throw new JobFailedException("automation.run.rules-invalid", "The rules of the run cannot be read: " + ex.Message, transient: false, ex);
                }
            },
            cancellationToken);

    public Task<bool> StartRunAsync(Guid runId, Guid jobId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) => c.Execute(tx, """
                UPDATE AutomationRuns SET state = 1, job_id = $j, started_utc = coalesce(started_utc, $now), error = NULL
                WHERE id = $id AND state IN (0, 1, 5)
                """, ("$j", jobId.ToDb()), ("$now", now.ToDb()), ("$id", runId.ToDb())) > 0,
            cancellationToken);

    public Task SetRunStateAsync(Guid runId, AutomationRunState state, string? reason, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                var terminal = state is AutomationRunState.Completed or AutomationRunState.Cancelled or AutomationRunState.Failed;
                c.Execute(tx, """
                    UPDATE AutomationRuns SET state = $s, error = coalesce($e, error), finished_utc = CASE WHEN $t = 1 THEN $now ELSE finished_utc END
                    WHERE id = $id AND state NOT IN (2, 3, 4)
                    """, ("$s", (int)state), ("$e", Truncate(reason, 2000)), ("$t", terminal ? 1 : 0), ("$now", now.ToDb()), ("$id", runId.ToDb()));
            },
            cancellationToken);

    public Task SetPreviewComparisonAsync(Guid runId, bool matches, CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => c.Execute(tx, "UPDATE AutomationRuns SET matches_preview = $m WHERE id = $id", ("$m", matches ? 1 : 0), ("$id", runId.ToDb())), cancellationToken);

    public Task<IReadOnlyList<AutomationRun>> ListOpenRunsAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<AutomationRun>>(c => ReadRuns(c, null, $"SELECT {RunColumns} FROM AutomationRuns WHERE state IN (0, 1, 5) ORDER BY id"), cancellationToken);

    private static List<AutomationRun> ReadRuns(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] parameters)
    {
        var list = new List<AutomationRun>();
        using var command = c.Command(tx, sql, parameters);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            var cursor = r.GetNullableString(8)?.ToGuid();
            list.Add(new AutomationRun
            {
                Id = r.GetString(0).ToGuid(),
                Mode = (AutomationRunMode)r.GetInt64(1),
                Trigger = (AutomationTriggerKind)r.GetInt64(2),
                TriggerJobId = r.GetNullableString(3)?.ToGuid(),
                Scope = new AutomationScope(r.GetNullableString(4)?.ToGuid(), r.GetNullableString(5)?.ToGuid()),
                Rules = AutomationJson.DeserializeRunRuleRefs(r.GetString(6)),
                State = (AutomationRunState)r.GetInt64(7),
                Cursor = cursor,
                ItemsMatched = r.GetInt64(9),
                Changes = r.GetInt64(10),
                Stale = r.GetInt64(11),
                Satisfied = r.GetInt64(12),
                Duplicates = r.GetInt64(13),
                InvalidTargets = r.GetInt64(14),
                Conflicts = r.GetInt64(15),
                Error = r.GetNullableString(16),
                RevertState = (AutomationRevertState)r.GetInt64(17),
                Reverted = r.GetInt64(18),
                KeptChanged = r.GetInt64(19),
                KeptGone = r.GetInt64(20),
                PreviewRunId = r.GetNullableString(21)?.ToGuid(),
                MatchesPreview = r.GetNullableInt64(22) is { } m ? m == 1 : null,
                JobId = r.GetNullableString(23)?.ToGuid(),
                CreatedUtc = r.GetInt64(24).ToTime(),
                StartedUtc = r.GetNullableInt64(25)?.ToTime(),
                FinishedUtc = r.GetNullableInt64(26)?.ToTime(),
                RevertedUtc = r.GetNullableInt64(27)?.ToTime(),
            });
        }

        return list;
    }

    // ================================================================== planning

    public Task<AutomationBatch> ReadBatchAsync(AutomationBatchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Limit is < 1 or > 5_000)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The batch size is 1 to 5,000.");
        }

        foreach (var condition in request.Conditions)
        {
            condition.Validate();
        }

        return _db.ReadAsync(
            c =>
            {
                // One read transaction: every query of the batch sees the same snapshot of the catalog.
                using var tx = c.BeginTransaction(deferred: true);
                if (request.After == EndCursor)
                {
                    return new AutomationBatch([], null, new HashSet<Guid>(), new HashSet<Guid>());
                }

                var context = ItemQueryContext.Load(c, tx);
                var perRule = new List<List<string>>(request.Conditions.Count);
                string? horizon = null;
                for (var i = 0; i < request.Conditions.Count; i++)
                {
                    var ids = MatchIds(c, tx, request, request.Conditions[i], context);
                    perRule.Add(ids);
                    if (ids.Count == request.Limit && (horizon is null || string.CompareOrdinal(ids[^1], horizon) < 0))
                    {
                        horizon = ids[^1];
                    }
                }

                var matches = new SortedDictionary<string, List<int>>(StringComparer.Ordinal);
                for (var i = 0; i < perRule.Count; i++)
                {
                    foreach (var id in perRule[i])
                    {
                        if (horizon is not null && string.CompareOrdinal(id, horizon) > 0)
                        {
                            break; // ids are ascending: beyond the horizon belongs to the next batch
                        }

                        if (!matches.TryGetValue(id, out var rules))
                        {
                            matches[id] = rules = [];
                        }

                        rules.Add(i);
                    }
                }

                var validTags = ExistingIds(c, tx, "SELECT id FROM Tags WHERE id IN (SELECT value FROM json_each($ids))", request.TagTargets);
                var validCollections = ExistingIds(c, tx, "SELECT id FROM Collections WHERE is_smart = 0 AND id IN (SELECT value FROM json_each($ids))", request.CollectionTargets);
                var states = ReadStates(c, tx, matches.Keys.ToList(), request.TagTargets, request.CollectionTargets);
                var items = matches.Where(m => states.ContainsKey(m.Key)).Select(m => new ItemMatch(states[m.Key], m.Value)).ToList();
                tx.Commit();
                return new AutomationBatch(items, horizon?.ToGuid(), validTags, validCollections);
            },
            cancellationToken);
    }

    private static List<string> MatchIds(SqliteConnection c, SqliteTransaction tx, AutomationBatchRequest request, SearchExpression condition, ItemQueryContext context)
    {
        var parameters = new List<(string, object?)> { ("$n", request.Limit) };
        var predicate = SearchExpressionSql.Compile(condition, context, request.Now, (n, v) => parameters.Add((n, v)));
        // The access path is stated (ADR-062): walk the primary-key index in id order and stop after the batch, whatever the predicate.
        // Left to the planner, a type or extension condition picked IX_LibraryItems_Extension and sorted every match for every batch.
        var sql = new System.Text.StringBuilder("SELECT i.id FROM LibraryItems i INDEXED BY sqlite_autoindex_LibraryItems_1 WHERE i.trashed_utc IS NULL");
        if (request.After is { } after)
        {
            sql.Append(" AND i.id > $after");
            parameters.Add(("$after", after.ToDb()));
        }

        if (request.Scope.SourceId is { } source)
        {
            sql.Append(" AND EXISTS (SELECT 1 FROM FileLocations fl WHERE fl.item_id = i.id AND fl.kind = 2 AND fl.source_id = $scopeSource)");
            parameters.Add(("$scopeSource", source.ToDb()));
        }

        if (request.Scope.ImportJobId is { } import)
        {
            sql.Append(" AND i.id IN (SELECT ij.item_id FROM ImportJobs ij WHERE ij.background_job_id = $scopeImport AND ij.item_id IS NOT NULL)");
            parameters.Add(("$scopeImport", import.ToDb()));
        }

        sql.Append(" AND (").Append(predicate).Append(") ORDER BY i.id LIMIT $n");
        var ids = new List<string>();
        using var command = c.Command(tx, sql.ToString(), [.. parameters]);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            ids.Add(r.GetString(0));
        }

        return ids;
    }

    private static HashSet<Guid> ExistingIds(SqliteConnection c, SqliteTransaction tx, string sql, IReadOnlyCollection<Guid> ids)
    {
        var set = new HashSet<Guid>();
        if (ids.Count == 0)
        {
            return set;
        }

        using var command = c.Command(tx, sql, ("$ids", JsonIds(ids)));
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            set.Add(r.GetString(0).ToGuid());
        }

        return set;
    }

    private static Dictionary<string, AutomationItemState> ReadStates(SqliteConnection c, SqliteTransaction tx, List<string> ids, IReadOnlyCollection<Guid> tags, IReadOnlyCollection<Guid> collections)
    {
        var result = new Dictionary<string, AutomationItemState>(StringComparer.Ordinal);
        if (ids.Count == 0)
        {
            return result;
        }

        var idJson = JsonSerializer.Serialize(ids);
        var tagSets = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        var collectionSets = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        if (tags.Count > 0)
        {
            using var command = c.Command(tx, "SELECT it.item_id, it.tag_id FROM ItemTags it WHERE it.item_id IN (SELECT value FROM json_each($ids)) AND it.tag_id IN (SELECT value FROM json_each($t))",
                ("$ids", idJson), ("$t", JsonIds(tags)));
            using var r = command.ExecuteReader();
            while (r.Read())
            {
                Add(tagSets, r.GetString(0), r.GetString(1).ToGuid());
            }
        }

        if (collections.Count > 0)
        {
            using var command = c.Command(tx, "SELECT ci.item_id, ci.collection_id FROM CollectionItems ci WHERE ci.item_id IN (SELECT value FROM json_each($ids)) AND ci.collection_id IN (SELECT value FROM json_each($c))",
                ("$ids", idJson), ("$c", JsonIds(collections)));
            using var r = command.ExecuteReader();
            while (r.Read())
            {
                Add(collectionSets, r.GetString(0), r.GetString(1).ToGuid());
            }
        }

        using (var command = c.Command(tx, "SELECT id, is_favorite FROM LibraryItems WHERE id IN (SELECT value FROM json_each($ids))", ("$ids", idJson)))
        using (var r = command.ExecuteReader())
        {
            while (r.Read())
            {
                var id = r.GetString(0);
                result[id] = new AutomationItemState(id.ToGuid(), r.GetInt64(1) == 1,
                    tagSets.TryGetValue(id, out var t) ? t : [], collectionSets.TryGetValue(id, out var co) ? co : []);
            }
        }

        return result;

        static void Add(Dictionary<string, HashSet<Guid>> sets, string item, Guid target)
        {
            if (!sets.TryGetValue(item, out var set))
            {
                sets[item] = set = [];
            }

            set.Add(target);
        }
    }

    private static string JsonIds(IEnumerable<Guid> ids) => JsonSerializer.Serialize(ids.Select(i => i.ToDb()));

    // ================================================================== commit (dry run and real run)

    public Task<BatchCommitResult> CommitBatchAsync(Guid runId, Guid? previousCursor, Guid? cursor, PlannedBatch batch, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return _db.WriteAsync(
            (c, tx) =>
            {
                using var command = c.Command(tx, "SELECT mode, state, cursor, next_seq, conflicts FROM AutomationRuns WHERE id = $id", ("$id", runId.ToDb()));
                using var r = command.ExecuteReader();
                if (!r.Read())
                {
                    throw new CatalogNotFoundException("The run no longer exists.");
                }

                var mode = (AutomationRunMode)r.GetInt64(0);
                var state = (AutomationRunState)r.GetInt64(1);
                var stored = r.GetNullableString(2)?.ToGuid();
                var seq = r.GetInt64(3);
                var conflictRows = r.GetInt64(4);
                r.Close();
                if (state is AutomationRunState.Completed or AutomationRunState.Cancelled or AutomationRunState.Failed || stored != previousCursor)
                {
                    return new BatchCommitResult(0, 0); // already committed (or the run was closed): never apply twice
                }

                int applied = 0, stale = 0;
                var reindex = new HashSet<Guid>();
                foreach (var change in batch.Changes)
                {
                    var changeState = AutomationChangeState.Planned;
                    long? addedUtc = null;
                    if (mode == AutomationRunMode.Apply)
                    {
                        var ok = Apply(c, tx, change, now, out addedUtc);
                        changeState = ok ? AutomationChangeState.Applied : AutomationChangeState.Stale;
                        if (ok)
                        {
                            applied++;
                            if (AutomationAction.SlotOf(change.Kind) != AutomationSlotKind.Favorite)
                            {
                                reindex.Add(change.ItemId);
                            }
                        }
                        else
                        {
                            stale++;
                        }
                    }
                    else
                    {
                        applied++;
                    }

                    c.Execute(tx, """
                        INSERT INTO AutomationChanges (run_id, seq, item_id, rule_id, action, target_id, before_value, after_value, before_added_utc, state)
                        VALUES ($r, $s, $i, $rule, $a, $t, $b, $af, $ba, $st)
                        """,
                        ("$r", runId.ToDb()), ("$s", seq++), ("$i", change.ItemId.ToDb()), ("$rule", change.RuleId.ToDb()), ("$a", (int)change.Kind),
                        ("$t", change.TargetId?.ToDb()), ("$b", change.Before ? 1 : 0), ("$af", change.After ? 1 : 0), ("$ba", addedUtc), ("$st", (int)changeState));
                }

                foreach (var conflict in batch.Conflicts)
                {
                    if (conflictRows++ >= MaxConflictRows)
                    {
                        continue;
                    }

                    c.Execute(tx, """
                        INSERT INTO AutomationConflicts (run_id, seq, item_id, slot, target_id, winner_rule_id, winner_action, loser_rule_id, loser_action)
                        VALUES ($r, $s, $i, $sl, $t, $w, $wa, $l, $la)
                        """,
                        ("$r", runId.ToDb()), ("$s", conflictRows), ("$i", conflict.ItemId.ToDb()), ("$sl", (int)conflict.Slot), ("$t", conflict.TargetId?.ToDb()),
                        ("$w", conflict.WinnerRuleId.ToDb()), ("$wa", (int)conflict.WinnerKind), ("$l", conflict.LoserRuleId.ToDb()), ("$la", (int)conflict.LoserKind));
                }

                c.Execute(tx, """
                    UPDATE AutomationRuns SET cursor = $cur, next_seq = $seq, items_matched = items_matched + $m, changes = changes + $ch, stale = stale + $st,
                        satisfied = satisfied + $sa, duplicates = duplicates + $du, invalid_targets = invalid_targets + $in, conflicts = conflicts + $co
                    WHERE id = $id
                    """,
                    ("$cur", (cursor ?? EndCursor).ToDb()), ("$seq", seq), ("$m", batch.Counts.Matched), ("$ch", applied), ("$st", stale),
                    ("$sa", batch.Counts.Satisfied), ("$du", batch.Counts.Duplicates), ("$in", batch.Counts.InvalidTargets), ("$co", batch.Conflicts.Count), ("$id", runId.ToDb()));
                SearchIndexWriter.ReindexMany(c, tx, reindex, _clock);
                return new BatchCommitResult(applied, stale);
            },
            cancellationToken);
    }

    /// <summary>
    /// The allowlist of catalog writes. Each statement changes the value only if it is still the planned "before" (and the item
    /// is not in Trash, and the target still exists and is a manual collection); otherwise nothing is written and the change is stale.
    /// </summary>
    private static bool Apply(SqliteConnection c, SqliteTransaction tx, PlannedChange change, DateTimeOffset now, out long? addedUtc)
    {
        addedUtc = null;
        var item = ("$i", (object?)change.ItemId.ToDb());
        var target = ("$t", (object?)change.TargetId?.ToDb());
        const string Live = "EXISTS (SELECT 1 FROM LibraryItems WHERE id = $i AND trashed_utc IS NULL)";
        switch (change.Kind)
        {
            case AutomationActionKind.AddTag:
                return c.Execute(tx, $"INSERT OR IGNORE INTO ItemTags (item_id, tag_id) SELECT $i, $t WHERE {Live} AND EXISTS (SELECT 1 FROM Tags WHERE id = $t)", item, target) == 1;
            case AutomationActionKind.RemoveTag:
                return c.Execute(tx, $"DELETE FROM ItemTags WHERE item_id = $i AND tag_id = $t AND {Live}", item, target) == 1;
            case AutomationActionKind.AddToCollection:
                return c.Execute(tx, $"""
                    INSERT OR IGNORE INTO CollectionItems (collection_id, item_id, added_utc)
                    SELECT $t, $i, $now WHERE {Live} AND EXISTS (SELECT 1 FROM Collections WHERE id = $t AND is_smart = 0)
                    """, item, target, ("$now", now.ToDb())) == 1;
            case AutomationActionKind.RemoveFromCollection:
                addedUtc = c.Scalar<long?>(tx, "SELECT added_utc FROM CollectionItems WHERE collection_id = $t AND item_id = $i", item, target);
                return c.Execute(tx, $"DELETE FROM CollectionItems WHERE collection_id = $t AND item_id = $i AND {Live} AND EXISTS (SELECT 1 FROM Collections WHERE id = $t AND is_smart = 0)", item, target) == 1;
            case AutomationActionKind.SetFavorite or AutomationActionKind.ClearFavorite:
                return c.Execute(tx, "UPDATE LibraryItems SET is_favorite = $after, modified_utc = $now WHERE id = $i AND is_favorite = $before AND trashed_utc IS NULL",
                    item, ("$after", change.After ? 1 : 0), ("$before", change.Before ? 1 : 0), ("$now", now.ToDb())) == 1;
            default:
                throw new InvalidOperationException("Unknown automation action."); // unreachable: validated when the rule was read
        }
    }

    public Task<AutomationPage<AutomationChangeRecord>> ListChangesAsync(Guid runId, long? afterSeq, int limit, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                var n = Math.Clamp(limit, 1, 500);
                var list = new List<AutomationChangeRecord>();
                using var command = c.Command(null, """
                    SELECT ch.seq, ch.item_id, i.display_name, ch.rule_id, ch.action, ch.target_id, coalesce(t.name, co.name), ch.before_value, ch.after_value, ch.state
                    FROM AutomationChanges ch
                    LEFT JOIN LibraryItems i ON i.id = ch.item_id
                    LEFT JOIN Tags t ON ch.action IN (1, 2) AND t.id = ch.target_id
                    LEFT JOIN Collections co ON ch.action IN (3, 4) AND co.id = ch.target_id
                    WHERE ch.run_id = $r AND ch.seq > $after
                    ORDER BY ch.seq LIMIT $n
                    """, ("$r", runId.ToDb()), ("$after", afterSeq ?? 0), ("$n", n));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new AutomationChangeRecord(r.GetInt64(0), r.GetString(1).ToGuid(), r.GetNullableString(2), r.GetString(3).ToGuid(), (AutomationActionKind)r.GetInt64(4),
                        r.GetNullableString(5)?.ToGuid(), r.GetNullableString(6), r.GetInt64(7) == 1, r.GetInt64(8) == 1, (AutomationChangeState)r.GetInt64(9)));
                }

                return new AutomationPage<AutomationChangeRecord>(list, list.Count == n ? list[^1].Seq : null);
            },
            cancellationToken);

    public Task<AutomationPage<AutomationConflictRecord>> ListConflictsAsync(Guid runId, long? afterSeq, int limit, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                var n = Math.Clamp(limit, 1, 500);
                var list = new List<AutomationConflictRecord>();
                using var command = c.Command(null, """
                    SELECT cf.seq, cf.item_id, i.display_name, cf.slot, cf.target_id, coalesce(t.name, co.name), cf.winner_rule_id, cf.winner_action, cf.loser_rule_id, cf.loser_action
                    FROM AutomationConflicts cf
                    LEFT JOIN LibraryItems i ON i.id = cf.item_id
                    LEFT JOIN Tags t ON cf.slot = 0 AND t.id = cf.target_id
                    LEFT JOIN Collections co ON cf.slot = 1 AND co.id = cf.target_id
                    WHERE cf.run_id = $r AND cf.seq > $after
                    ORDER BY cf.seq LIMIT $n
                    """, ("$r", runId.ToDb()), ("$after", afterSeq ?? 0), ("$n", n));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new AutomationConflictRecord(r.GetInt64(0), r.GetString(1).ToGuid(), r.GetNullableString(2), (AutomationSlotKind)r.GetInt64(3),
                        r.GetNullableString(4)?.ToGuid(), r.GetNullableString(5), r.GetString(6).ToGuid(), (AutomationActionKind)r.GetInt64(7),
                        r.GetString(8).ToGuid(), (AutomationActionKind)r.GetInt64(9)));
                }

                return new AutomationPage<AutomationConflictRecord>(list, list.Count == n ? list[^1].Seq : null);
            },
            cancellationToken);

    public Task<IReadOnlyDictionary<AutomationActionKind, long>> CountChangesByKindAsync(Guid runId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyDictionary<AutomationActionKind, long>>(
            c =>
            {
                var counts = new Dictionary<AutomationActionKind, long>();
                using var command = c.Command(null, "SELECT action, count(*) FROM AutomationChanges WHERE run_id = $r AND state IN (0, 1, 2, 3, 4) GROUP BY action", ("$r", runId.ToDb()));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    counts[(AutomationActionKind)r.GetInt64(0)] = r.GetInt64(1);
                }

                return counts;
            },
            cancellationToken);

    public Task<bool> SameChangesAsync(Guid previewRunId, Guid applyRunId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                const string Changes = "SELECT item_id, rule_id, action, coalesce(target_id, ''), before_value, after_value FROM AutomationChanges WHERE run_id = $r AND state <> 5";
                const string Conflicts = "SELECT item_id, slot, coalesce(target_id, ''), winner_rule_id, winner_action, loser_rule_id, loser_action FROM AutomationConflicts WHERE run_id = $r";
                (string, object?)[] p = [("$p", previewRunId.ToDb()), ("$a", applyRunId.ToDb())];
                long Diff(string set) => c.Scalar<long>(null,
                    $"SELECT (SELECT count(*) FROM ({set.Replace("$r", "$p", StringComparison.Ordinal)} EXCEPT {set.Replace("$r", "$a", StringComparison.Ordinal)})) + (SELECT count(*) FROM ({set.Replace("$r", "$a", StringComparison.Ordinal)} EXCEPT {set.Replace("$r", "$p", StringComparison.Ordinal)}))", p);
                var stale = c.Scalar<long>(null, "SELECT count(*) FROM AutomationChanges WHERE run_id = $a AND state = 5", p);
                var counts = c.Scalar<long>(null, """
                    SELECT count(*) FROM AutomationRuns a JOIN AutomationRuns b ON b.id = $a
                    WHERE a.id = $p AND a.conflicts = b.conflicts AND a.satisfied = b.satisfied AND a.items_matched = b.items_matched AND a.invalid_targets = b.invalid_targets
                    """, p);
                return stale == 0 && counts == 1 && Diff(Changes) == 0 && Diff(Conflicts) == 0;
            },
            cancellationToken);

    // ================================================================== undo

    public Task<bool> BeginRevertAsync(Guid runId, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) => c.Execute(tx, "UPDATE AutomationRuns SET revert_state = 1 WHERE id = $id AND mode = 1 AND state IN (2, 3, 4) AND revert_state IN (0, 1)", ("$id", runId.ToDb())) > 0,
            cancellationToken);

    public Task<RevertBatchResult> RevertBatchAsync(Guid runId, int limit, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                if (c.Scalar<long>(tx, "SELECT count(*) FROM AutomationRuns WHERE id = $id AND mode = 1 AND revert_state = 1", ("$id", runId.ToDb())) == 0)
                {
                    return new RevertBatchResult(0, 0, 0, 0);
                }

                var rows = new List<(long Seq, Guid Item, AutomationActionKind Kind, Guid? Target, bool Before, bool After, long? Added)>();
                using (var command = c.Command(tx, """
                    SELECT seq, item_id, action, target_id, before_value, after_value, before_added_utc FROM AutomationChanges INDEXED BY IX_AutomationChanges_State
                    WHERE run_id = $r AND state = 1 ORDER BY seq DESC LIMIT $n
                    """, ("$r", runId.ToDb()), ("$n", Math.Clamp(limit, 1, 5_000))))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        rows.Add((r.GetInt64(0), r.GetString(1).ToGuid(), (AutomationActionKind)r.GetInt64(2), r.GetNullableString(3)?.ToGuid(), r.GetInt64(4) == 1, r.GetInt64(5) == 1, r.GetNullableInt64(6)));
                    }
                }

                int reverted = 0, keptChanged = 0, keptGone = 0;
                var reindex = new HashSet<Guid>();
                foreach (var row in rows)
                {
                    var state = Undo(c, tx, row.Kind, row.Item, row.Target, row.Before, row.After, row.Added, now);
                    switch (state)
                    {
                        case AutomationChangeState.Reverted:
                            reverted++;
                            if (AutomationAction.SlotOf(row.Kind) != AutomationSlotKind.Favorite)
                            {
                                reindex.Add(row.Item);
                            }

                            break;
                        case AutomationChangeState.KeptChanged:
                            keptChanged++;
                            break;
                        default:
                            keptGone++;
                            break;
                    }

                    c.Execute(tx, "UPDATE AutomationChanges SET state = $s WHERE run_id = $r AND seq = $q AND state = 1", ("$s", (int)state), ("$r", runId.ToDb()), ("$q", row.Seq));
                }

                c.Execute(tx, "UPDATE AutomationRuns SET reverted = reverted + $a, kept_changed = kept_changed + $b, kept_gone = kept_gone + $g WHERE id = $id",
                    ("$a", reverted), ("$b", keptChanged), ("$g", keptGone), ("$id", runId.ToDb()));
                SearchIndexWriter.ReindexMany(c, tx, reindex, _clock);
                return new RevertBatchResult(rows.Count, reverted, keptChanged, keptGone);
            },
            cancellationToken);

    /// <summary>
    /// Exact inverse of <see cref="Apply"/>: the previous value is restored only while the slot still holds the value the run set.
    /// If it was changed since (by the user or another run) it is left alone (<see cref="AutomationChangeState.KeptChanged"/>); if the
    /// item, tag or collection is gone it is reported (<see cref="AutomationChangeState.KeptGone"/>). Items in Trash are restored too
    /// (undo concerns metadata, not visibility).
    /// </summary>
    private static AutomationChangeState Undo(SqliteConnection c, SqliteTransaction tx, AutomationActionKind kind, Guid itemId, Guid? targetId, bool before, bool after, long? addedUtc, DateTimeOffset now)
    {
        var item = ("$i", (object?)itemId.ToDb());
        var target = ("$t", (object?)targetId?.ToDb());
        var itemExists = c.Scalar<long>(tx, "SELECT count(*) FROM LibraryItems WHERE id = $i", item) > 0;
        if (!itemExists)
        {
            return AutomationChangeState.KeptGone;
        }

        switch (kind)
        {
            case AutomationActionKind.AddTag:
                if (c.Execute(tx, "DELETE FROM ItemTags WHERE item_id = $i AND tag_id = $t", item, target) == 1)
                {
                    return AutomationChangeState.Reverted;
                }

                return c.Scalar<long>(tx, "SELECT count(*) FROM Tags WHERE id = $t", target) == 0 ? AutomationChangeState.KeptGone : AutomationChangeState.KeptChanged;
            case AutomationActionKind.RemoveTag:
                if (c.Scalar<long>(tx, "SELECT count(*) FROM Tags WHERE id = $t", target) == 0)
                {
                    return AutomationChangeState.KeptGone;
                }

                return c.Execute(tx, "INSERT OR IGNORE INTO ItemTags (item_id, tag_id) VALUES ($i, $t)", item, target) == 1
                    ? AutomationChangeState.Reverted : AutomationChangeState.KeptChanged;
            case AutomationActionKind.AddToCollection:
                if (c.Execute(tx, "DELETE FROM CollectionItems WHERE collection_id = $t AND item_id = $i", item, target) == 1)
                {
                    return AutomationChangeState.Reverted;
                }

                return c.Scalar<long>(tx, "SELECT count(*) FROM Collections WHERE id = $t AND is_smart = 0", target) == 0 ? AutomationChangeState.KeptGone : AutomationChangeState.KeptChanged;
            case AutomationActionKind.RemoveFromCollection:
                if (c.Scalar<long>(tx, "SELECT count(*) FROM Collections WHERE id = $t AND is_smart = 0", target) == 0)
                {
                    return AutomationChangeState.KeptGone;
                }

                return c.Execute(tx, "INSERT OR IGNORE INTO CollectionItems (collection_id, item_id, added_utc) VALUES ($t, $i, $a)", item, target, ("$a", addedUtc ?? now.ToDb())) == 1
                    ? AutomationChangeState.Reverted : AutomationChangeState.KeptChanged;
            case AutomationActionKind.SetFavorite or AutomationActionKind.ClearFavorite:
                return c.Execute(tx, "UPDATE LibraryItems SET is_favorite = $b, modified_utc = $now WHERE id = $i AND is_favorite = $a",
                    item, ("$b", before ? 1 : 0), ("$a", after ? 1 : 0), ("$now", now.ToDb())) == 1
                    ? AutomationChangeState.Reverted : AutomationChangeState.KeptChanged;
            default:
                return AutomationChangeState.KeptGone; // an unknown stored action is never interpreted
        }
    }

    public Task<AutomationRun?> CompleteRevertAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                if (c.Scalar<long>(tx, "SELECT count(*) FROM AutomationChanges WHERE run_id = $id AND state = 1", ("$id", runId.ToDb())) == 0)
                {
                    c.Execute(tx, """
                        UPDATE AutomationRuns SET revert_state = CASE WHEN kept_changed + kept_gone = 0 THEN 2 ELSE 3 END, reverted_utc = coalesce(reverted_utc, $now)
                        WHERE id = $id AND revert_state = 1
                        """, ("$id", runId.ToDb()), ("$now", now.ToDb()));
                }

                return ReadRuns(c, tx, $"SELECT {RunColumns} FROM AutomationRuns WHERE id = $id", ("$id", runId.ToDb())).FirstOrDefault();
            },
            cancellationToken);

    // ================================================================== triggers, watcher setting

    public Task<IReadOnlyList<PendingTrigger>> ListPendingTriggersAsync(DateTimeOffset sinceUtc, int limit, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<PendingTrigger>>(
            c =>
            {
                var list = new List<PendingTrigger>();
                using var command = c.Command(null, """
                    SELECT j.id, j.job_type, j.payload_json, j.finished_utc FROM BackgroundJobs j
                    WHERE j.state = $done AND j.job_type IN ('FolderScan', 'ManagedImport') AND j.finished_utc >= $since
                      AND NOT EXISTS (SELECT 1 FROM AutomationRuns r WHERE r.trigger_job_id = j.id)
                    ORDER BY j.finished_utc, j.id LIMIT $n
                    """, ("$done", (int)JobState.Completed), ("$since", sinceUtc.ToDb()), ("$n", Math.Clamp(limit, 1, 500)));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    var scan = r.GetString(1) == nameof(JobKind.FolderScan);
                    Guid? source = null;
                    if (scan)
                    {
                        try
                        {
                            source = JobJson.Deserialize<FolderScanPayload>(r.GetNullableString(2), "payload").SourceId;
                        }
                        catch (JobFailedException)
                        {
                            continue;
                        }
                    }

                    list.Add(new PendingTrigger(r.GetString(0).ToGuid(), scan ? AutomationTriggerKind.Scan : AutomationTriggerKind.Import, source, r.GetInt64(3).ToTime()));
                }

                return list;
            },
            cancellationToken);

    public Task<bool> IsWatchingEnabledAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => LibrarySettings.Get(c, null, WatchingKey) == "1", cancellationToken);

    public Task SetWatchingEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => LibrarySettings.Set(c, tx, WatchingKey, enabled ? "1" : "0"), cancellationToken);

    // ================================================================== schedules

    public Task<IReadOnlyList<ScanSchedule>> ListSchedulesAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<ScanSchedule>>(
            c =>
            {
                var list = new List<ScanSchedule>();
                using var command = c.Command(null, $"SELECT {ScheduleColumns} FROM AutomationSchedules ORDER BY created_utc, id");
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new ScanSchedule
                    {
                        Id = r.GetString(0).ToGuid(),
                        Kind = (ScanScheduleKind)r.GetInt64(1),
                        IntervalMinutes = (int)r.GetInt64(2),
                        TimeOfDayMinutes = (int)r.GetInt64(3),
                        Days = (ScheduleDays)r.GetInt64(4),
                        SourceId = r.GetNullableString(5)?.ToGuid(),
                        IsEnabled = r.GetInt64(6) == 1,
                        CreatedUtc = r.GetInt64(7).ToTime(),
                        ModifiedUtc = r.GetInt64(8).ToTime(),
                        LastRunUtc = r.GetNullableInt64(9)?.ToTime(),
                        LastResult = r.GetNullableString(10),
                    });
                }

                return list;
            },
            cancellationToken);

    public Task SaveScheduleAsync(ScanSchedule schedule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        schedule.Validate();
        return _db.WriteAsync(
            (c, tx) =>
            {
                var exists = c.Scalar<long>(tx, "SELECT count(*) FROM AutomationSchedules WHERE id = $id", ("$id", schedule.Id.ToDb())) > 0;
                if (!exists && c.Scalar<long>(tx, "SELECT count(*) FROM AutomationSchedules") >= ScanSchedule.MaxSchedules)
                {
                    throw new CatalogConflictException($"At most {ScanSchedule.MaxSchedules} schedules can exist.");
                }

                c.Execute(tx, """
                    INSERT INTO AutomationSchedules (id, kind, interval_min, time_of_day, days, source_id, is_enabled, created_utc, modified_utc, last_run_utc, last_result)
                    VALUES ($id, $k, $iv, $tod, $d, $s, $e, $c, $m, $lr, $res)
                    ON CONFLICT (id) DO UPDATE SET kind = excluded.kind, interval_min = excluded.interval_min, time_of_day = excluded.time_of_day,
                        days = excluded.days, source_id = excluded.source_id, is_enabled = excluded.is_enabled, modified_utc = excluded.modified_utc
                    """,
                    ("$id", schedule.Id.ToDb()), ("$k", (int)schedule.Kind), ("$iv", Math.Clamp(schedule.IntervalMinutes, ScanSchedule.MinIntervalMinutes, ScanSchedule.MaxIntervalMinutes)),
                    ("$tod", schedule.TimeOfDayMinutes), ("$d", (int)(schedule.Days & ScheduleDays.All)), ("$s", schedule.SourceId?.ToDb()), ("$e", schedule.IsEnabled ? 1 : 0),
                    ("$c", schedule.CreatedUtc.ToDb()), ("$m", schedule.ModifiedUtc.ToDb()), ("$lr", schedule.LastRunUtc?.ToDb()), ("$res", schedule.LastResult));
            },
            cancellationToken);
    }

    public Task<bool> DeleteScheduleAsync(Guid id, CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => c.Execute(tx, "DELETE FROM AutomationSchedules WHERE id = $id", ("$id", id.ToDb())) > 0, cancellationToken);

    public Task MarkScheduleRunAsync(Guid id, DateTimeOffset runUtc, string result, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) => c.Execute(tx, "UPDATE AutomationSchedules SET last_run_utc = $t, last_result = $r WHERE id = $id",
                ("$t", runUtc.ToDb()), ("$r", Truncate(result, 200)), ("$id", id.ToDb())),
            cancellationToken);

    private static string? Truncate(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];
}
