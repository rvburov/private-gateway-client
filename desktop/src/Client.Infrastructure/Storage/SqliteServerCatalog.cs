using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using PrivateGateway.Client.Application.Import;
using PrivateGateway.Client.Application.Secrets;
using PrivateGateway.Client.Application.Servers;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Servers;

namespace PrivateGateway.Client.Infrastructure.Storage;

/// <summary>
/// Свои серверы пользователя в SQLite (таблицы servers и subscriptions). Описание без секретов
/// лежит в базе JSON-ом, секретная часть — в хранилище ОС под ключом server:&lt;id&gt;. Выбранный
/// сервер — ключ selected_server в таблице settings. Список держится в памяти и меняется вместе
/// с базой.
/// </summary>
public sealed class SqliteServerCatalog : IServerCatalog, IServerStore
{
    private const string SelectedKey = "selected_server";

    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SqliteDatabase _database;
    private readonly ISecretStore _secrets;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private List<Row>? _rows;
    private List<ServerSubscription>? _subscriptions;
    private string? _selectedId;

    public SqliteServerCatalog(SqliteDatabase database, ISecretStore secrets, TimeProvider time)
    {
        _database = database;
        _secrets = secrets;
        _time = time;
        RetiredSecrets.Cleanup(database, secrets);
    }

    public event EventHandler? Changed;

    public IReadOnlyList<ServerProfile> Servers
    {
        get
        {
            lock (_gate)
            {
                return [.. Rows.Select(r => r.Profile)];
            }
        }
    }

    public IReadOnlyList<ServerSubscription> Subscriptions
    {
        get
        {
            lock (_gate)
            {
                EnsureLoaded();
                return [.. _subscriptions!];
            }
        }
    }

    public ServerProfile? Selected
    {
        get
        {
            lock (_gate)
            {
                return Rows.Find(r => r.Profile.Id == _selectedId)?.Profile;
            }
        }
    }

    public bool CanStoreSecrets => _secrets.IsAvailable;

    public string SecretStoreName => _secrets.Name;

    // ── Выбор и правки ───────────────────────────────────────────────────────

    public void Choose(string serverId)
    {
        lock (_gate)
        {
            var row = Rows.Find(r => r.Profile.Id == serverId);
            if (row is null || _selectedId == serverId)
            {
                return;
            }

            var now = _time.GetUtcNow();
            Execute("UPDATE servers SET last_used_at = $at WHERE id = $id", ("$at", Text(now)), ("$id", serverId));
            SaveSelected(serverId);
            Replace(row with { Profile = row.Profile with { LastUsedAt = now } });
            _selectedId = serverId;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetFavorite(string serverId, bool isFavorite)
    {
        lock (_gate)
        {
            var row = Rows.Find(r => r.Profile.Id == serverId);
            if (row is null || row.Profile.IsFavorite == isFavorite)
            {
                return;
            }

            Execute("UPDATE servers SET is_favorite = $value WHERE id = $id", ("$value", isFavorite ? 1 : 0), ("$id", serverId));
            Replace(row with { Profile = row.Profile with { IsFavorite = isFavorite } });
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Rename(string serverId, string name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        lock (_gate)
        {
            var row = Rows.Find(r => r.Profile.Id == serverId);
            if (row is null || trimmed.Length == 0 || row.Profile.Name == trimmed)
            {
                return;
            }

            Execute("UPDATE servers SET custom_name = $name WHERE id = $id", ("$name", trimmed), ("$id", serverId));
            Replace(row with { Profile = row.Profile with { Name = trimmed }, CustomName = trimmed });
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Remove(string serverId)
    {
        lock (_gate)
        {
            var row = Rows.Find(r => r.Profile.Id == serverId);
            if (row is null)
            {
                return;
            }

            using var connection = _database.Open();
            using var transaction = connection.BeginTransaction();
            Run(connection, transaction, "DELETE FROM servers WHERE id = $id", ("$id", serverId));
            // При отказе ОС строка откатывается вместе с транзакцией; сам DELETE проверяется до удаления ключа.
            _secrets.Delete(SecretKey(serverId));
            transaction.Commit();
            Rows.Remove(row);
            if (_selectedId == serverId)
            {
                _selectedId = null;
                SaveSelected(null);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Пинг меряет служба, а списки подписок по адресам загружаются отдельно — здесь только уведомление.</summary>
    /// <summary>Сам каталог пинг не меряет — это делает служба через <see cref="UserOrDemoCatalog"/>.</summary>
    public Task<bool> RefreshAsync(CancellationToken cancellationToken = default)
    {
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.FromResult(false);
    }

    public void SetLatency(IReadOnlyDictionary<string, int?> latency) =>
        SetLatency(latency.ToDictionary(p => p.Key, p => new LatencyResult(p.Value, p.Value is null ? LatencyFailure.NoResponse : null)));

    public void SetLatency(IReadOnlyDictionary<string, LatencyResult> latency)
    {
        ArgumentNullException.ThrowIfNull(latency);
        lock (_gate)
        {
            foreach (var (id, result) in latency)
            {
                if (Rows.Find(r => r.Profile.Id == id) is { } row)
                {
                    var at = result.CheckedAt ?? _time.GetUtcNow();
                    Execute("UPDATE servers SET latency_ms = $ms, latency_failure = $failure, latency_diagnostic = $diagnostic, latency_checked_at = $at, "
                        + "last_success_latency_ms = CASE WHEN $ms IS NOT NULL THEN $ms ELSE last_success_latency_ms END, "
                        + "last_success_latency_at = CASE WHEN $ms IS NOT NULL THEN $at ELSE last_success_latency_at END WHERE id = $id",
                        ("$ms", (object?)result.Milliseconds ?? DBNull.Value), ("$failure", result.Failure is { } failure ? (int)failure : DBNull.Value),
                        ("$diagnostic", (object?)result.Diagnostic ?? DBNull.Value), ("$at", Text(at)), ("$id", id));
                    Replace(row with
                    {
                        Profile = row.Profile with
                        {
                            LatencyMs = result.Milliseconds,
                            LatencyFailure = result.Failure,
                            LatencyDiagnostic = result.Diagnostic,
                            LatencyCheckedAt = at,
                            IsMeasuringLatency = false,
                            IsLatencyStale = false,
                            LatencyRoute = result.Route,
                            LastSuccessfulLatencyMs = result.Milliseconds ?? row.Profile.LastSuccessfulLatencyMs,
                            LastSuccessfulLatencyAt = result.Milliseconds is not null ? at : row.Profile.LastSuccessfulLatencyAt,
                        }
                    });
                }
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Промежуточное состояние не записываем на диск: после сбоя окна замер не остается вечным.</summary>
    public void SetMeasuringLatency(bool measuring)
    {
        lock (_gate)
        {
            foreach (var row in Rows.ToArray())
            {
                var unfinished = !measuring && row.Profile.IsMeasuringLatency
                    && (row.Profile.LatencyMs is not null || row.Profile.LatencyFailure is not null);
                Replace(row with { Profile = row.Profile with { IsMeasuringLatency = measuring, IsLatencyStale = row.Profile.IsLatencyStale || unfinished } });
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Старое число остается историей; после смены пути или пяти минут оно не считается текущей доступностью.</summary>
    public void InvalidateLatency(bool expiredOnly = false)
    {
        var changed = false;
        lock (_gate)
        {
            var cutoff = _time.GetUtcNow().AddMinutes(-5);
            foreach (var row in Rows.ToArray())
            {
                if (!row.Profile.IsLatencyStale && (row.Profile.LatencyMs is not null || row.Profile.LatencyFailure is not null)
                    && (!expiredOnly || row.Profile.LatencyCheckedAt is null || row.Profile.LatencyCheckedAt < cutoff))
                {
                    Replace(row with { Profile = row.Profile with { IsLatencyStale = true } });
                    changed = true;
                }
            }
        }
        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RememberExit(string serverId, string ip)
    {
        ArgumentException.ThrowIfNullOrEmpty(serverId);
        ArgumentException.ThrowIfNullOrEmpty(ip);
        lock (_gate)
        {
            if (Rows.Find(r => r.Profile.Id == serverId) is not { } row || row.Profile.ExitIp == ip)
            {
                return;
            }

            Execute("UPDATE servers SET exit_ip = $ip WHERE id = $id", ("$ip", ip), ("$id", serverId));
            Replace(row with { Profile = row.Profile with { ExitIp = ip } });
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ── Импорт ───────────────────────────────────────────────────────────────

    public int CountDuplicates(IReadOnlyList<ServerDefinition> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);
        lock (_gate)
        {
            var known = Known(servers);
            return servers.Count(s => !known.Add(Key(s)));
        }
    }

    public int CountRenewals(IReadOnlyList<ServerDefinition> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);
        lock (_gate)
        {
            return Renewals(servers).Count;
        }
    }

    public ImportOutcome Add(IReadOnlyList<ServerDefinition> servers, string? groupName, Uri? subscriptionUrl = null)
    {
        ArgumentNullException.ThrowIfNull(servers);
        if (!_secrets.IsAvailable)
        {
            throw new InvalidOperationException($"{_secrets.Name} недоступно: серверы с секретами сохранить нельзя");
        }

        var added = 0;
        var duplicates = 0;
        var renewed = 0;
        lock (_gate)
        {
            var known = Known(servers);
            var fresh = new List<ServerDefinition>();
            foreach (var server in servers)
            {
                if (known.Add(Key(server)))
                {
                    fresh.Add(server);
                }
                else
                {
                    duplicates++;
                }
            }

            // Обновление защиты и новые серверы — одной транзакцией: при сбое не остается ни того, ни другого.
            var renewals = Renewals(servers);
            if (fresh.Count > 0 || renewals.Count > 0)
            {
                var now = _time.GetUtcNow();
                using var connection = _database.Open();
                using var transaction = connection.BeginTransaction();
                // Записанное в хранилище ОС в этой попытке: при сбое база откатится, а их — удалить.
                var saved = new List<string>();
                string? groupId = null;
                string? existing = null;
                var newRows = new List<Row>();
                string? select = null;
                try
                {
                    foreach (var (id, definition) in renewals)
                    {
                        Run(connection, transaction, "UPDATE servers SET definition = $definition WHERE id = $id",
                            ("$definition", JsonSerializer.Serialize(definition, Json)), ("$id", id));
                    }

                    // Та же ссылка подписки или то же название группы без адреса — в существующую группу, а не в новую (решение
                    // 528): повторно добавленная подписка давала вторую группу с тем же названием.
                    existing = fresh.Count == 0 || string.IsNullOrWhiteSpace(groupName) ? null
                        : subscriptionUrl is not null ? ((IServerStore)this).SubscriptionFor(subscriptionUrl)
                        : Groups.Find(g => g.Address is null && SubscriptionUrl(g.Id) is null
                            && string.Equals(g.Name.Trim(), groupName.Trim(), StringComparison.OrdinalIgnoreCase))?.Id;
                    if (existing is not null)
                    {
                        groupId = existing;
                    }
                    else if (fresh.Count > 0 && !string.IsNullOrWhiteSpace(groupName))
                    {
                        groupId = "sub-" + Guid.NewGuid().ToString("N");
                        if (subscriptionUrl is not null)
                        {
                            Save(saved, SubscriptionKey(groupId), subscriptionUrl.ToString());
                        }

                        Run(connection, transaction,
                            "INSERT INTO subscriptions (id, name, position, updated_at, created_at, address) "
                            + "VALUES ($id, $name, (SELECT COALESCE(MAX(position), 0) + 1 FROM subscriptions), $at, $at, $address)",
                            ("$id", groupId), ("$name", groupName.Trim()), ("$at", Text(now)),
                            ("$address", subscriptionUrl is null ? null : SubscriptionAddress.Mask(subscriptionUrl)));
                    }

                    var position = Rows.Count == 0 ? 0 : Rows.Max(r => r.Position);
                    foreach (var server in fresh)
                    {
                        var id = "srv-" + Guid.NewGuid().ToString("N");
                        position++;
                        // Секрет — первым: если хранилище откажет, строки в базе не останется.
                        Save(saved, SecretKey(id), SecretText(server));
                        Run(connection, transaction,
                            "INSERT INTO servers (id, subscription_id, position, definition, created_at) "
                            + "VALUES ($id, $group, $position, $definition, $at)",
                            ("$id", id), ("$group", groupId), ("$position", position),
                            ("$definition", JsonSerializer.Serialize(Stored.From(server), Json)), ("$at", Text(now)));
                        newRows.Add(new Row(ToProfile(id, Stored.From(server), groupId, null, null, false, null), position, Endpoint(server), server.Name));
                        added++;
                    }

                    if (_selectedId is null && newRows.Count > 0)
                    {
                        select = newRows[0].Profile.Id;
                        Run(connection, transaction,
                            "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                            ("$key", SelectedKey), ("$value", select));
                    }

                    transaction.Commit();
                }
                catch
                {
                    saved.ForEach(_secrets.Delete);
                    throw;
                }

                renewed = renewals.Count;
                _selectedId ??= select;
                Rows.AddRange(newRows);
                if (groupId is not null && existing is null)
                {
                    _subscriptions!.Add(new ServerSubscription(groupId, groupName!.Trim(), now,
                        subscriptionUrl is null ? null : SubscriptionAddress.Mask(subscriptionUrl)));
                }
            }
        }

        if (added > 0 || renewed > 0)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return new ImportOutcome(added, duplicates, renewed);
    }

    /// <summary>
    /// Тот же сервер импортирован снова (решение 484): защита — закрепленный сертификат, отпечаток, ALPN — берется из новой ссылки, а
    /// название, группа, избранное и выбор остаются. Так сервер с самоподписанным сертификатом, сохраненный до закрепления, чинится
    /// той же ссылкой с «pcs», а смена сертификата — новой. Для каждого сохраненного — первый из импорта, чья защита отличается (как на
    /// Android и iOS). Серверы подписки с адресом не трогаются: их защиту ведет обновление подписки, иначе импорт и обновление
    /// переписывали бы ее по очереди. Ничего не пишет — только считает.
    /// </summary>
    private List<(string Id, Stored Definition)> Renewals(IReadOnlyList<ServerDefinition> servers)
    {
        var renewable = RenewableByKey(servers);
        var changes = new List<(string Id, Stored Definition)>();
        foreach (var server in servers)
        {
            if (!renewable.TryGetValue(Key(server), out var id) || changes.Exists(c => c.Id == id))
            {
                continue;
            }

            var definition = Scalar("SELECT definition FROM servers WHERE id = $id", ("$id", id)) as string;
            var stored = definition is null ? null : JsonSerializer.Deserialize<Stored>(definition, Json);
            if (stored is not null
                && JsonSerializer.Serialize(stored.Security, Json) != JsonSerializer.Serialize(server.Security, Json))
            {
                changes.Add((id, stored with { Security = server.Security }));
            }
        }

        return changes;
    }

    public bool Contains(string serverId)
    {
        lock (_gate)
        {
            return Rows.Exists(r => r.Profile.Id == serverId);
        }
    }

    public ServerDefinition? Definition(string serverId)
    {
        string definition;
        lock (_gate)
        {
            var row = Rows.Find(r => r.Profile.Id == serverId);
            if (row is null)
            {
                return null;
            }

            definition = Scalar("SELECT definition FROM servers WHERE id = $id", ("$id", serverId)) as string ?? string.Empty;
        }

        return JsonSerializer.Deserialize<Stored>(definition, Json)!.ToDefinition(Credentials(serverId));
    }

    private ServerCredentials Credentials(string serverId) =>
        _secrets.IsAvailable && _secrets.Read(SecretKey(serverId)) is { } secret
            ? JsonSerializer.Deserialize<ServerCredentials>(secret, Json)!
            : new ServerCredentials();

    // ── Подписки ─────────────────────────────────────────────────────────────

    public Uri? SubscriptionUrl(string subscriptionId) =>
        _secrets.IsAvailable
        && _secrets.Read(SubscriptionKey(subscriptionId)) is { } text
        && Uri.TryCreate(text, UriKind.Absolute, out var url)
            ? url
            : null;

    public SubscriptionUpdate? TryApplyUpdate(string subscriptionId, Uri expectedUrl, IReadOnlyList<ServerDefinition> servers, bool complete = true)
    {
        lock (_gate)
        {
            return Groups.Exists(g => g.Id == subscriptionId) && SubscriptionUrl(subscriptionId) == expectedUrl
                ? ApplyUpdate(subscriptionId, servers, complete) : null;
        }
    }

    public SubscriptionUpdate ApplyUpdate(string subscriptionId, IReadOnlyList<ServerDefinition> servers, bool complete = true)
    {
        ArgumentNullException.ThrowIfNull(servers);
        if (servers.Count == 0)
        {
            throw new ArgumentException("Пустой список не заменяет подписку — прошлый остается", nameof(servers));
        }

        if (!_secrets.IsAvailable)
        {
            throw new InvalidOperationException($"{_secrets.Name} недоступно: серверы с секретами сохранить нельзя");
        }

        SubscriptionUpdate result;
        List<Row> removed;
        lock (_gate)
        {
            var index = Groups.FindIndex(s => s.Id == subscriptionId);
            if (index < 0)
            {
                throw new ArgumentException("Нет такой подписки", nameof(subscriptionId));
            }

            // Свой сервер узнается сначала точно (как дубль при импорте), потом по выходу: тот же
            // протокол, адрес, порт и данные доступа — поставщик мог поправить SNI или путь.
            var own = Rows.Where(r => r.Profile.SubscriptionId == subscriptionId).ToList();
            var ownByKey = new Dictionary<string, Row>(StringComparer.Ordinal);
            var ownByExit = new Dictionary<string, Row>(StringComparer.Ordinal);
            foreach (var row in own)
            {
                var secret = _secrets.Read(SecretKey(row.Profile.Id));
                ownByKey.TryAdd(row.Endpoint + "|" + secret, row);
                ownByExit.TryAdd(Exit(row.Profile.Protocol, row.Profile.Host, row.Profile.Port, secret), row);
            }

            // Сервер, который уже есть в другой группе, второй раз не добавляется — как при импорте.
            var elsewhere = Known(servers, r => r.Profile.SubscriptionId != subscriptionId);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var kept = new List<(Row Row, ServerDefinition Server)>();
            var keptIds = new HashSet<string>(StringComparer.Ordinal);
            var unmatched = new List<ServerDefinition>();
            foreach (var server in servers.Where(server => seen.Add(Key(server))))
            {
                if (ownByKey.TryGetValue(Key(server), out var row) && keptIds.Add(row.Profile.Id))
                {
                    kept.Add((row, server));
                }
                else
                {
                    unmatched.Add(server);
                }
            }

            var fresh = new List<ServerDefinition>();
            foreach (var server in unmatched)
            {
                // Точное совпадение в другой группе важнее похожего выхода в обновляемой.
                if (elsewhere.Contains(Key(server)))
                {
                    continue;
                }

                var exit = Exit(server.Protocol, server.Host, server.Port, SecretText(server));
                if (ownByExit.TryGetValue(exit, out var row) && keptIds.Add(row.Profile.Id))
                {
                    kept.Add((row, server));
                }
                else
                {
                    fresh.Add(server);
                }
            }

            // Поврежденные строки и дубли из чужих групп не доказывают, что сервер исчез.
            var canRemove = complete && (kept.Count > 0 || fresh.Count > 0);
            var gone = canRemove ? own.Where(r => !keptIds.Contains(r.Profile.Id)).ToList() : [];
            var selectedGone = gone.Find(r => r.Profile.Id == _selectedId);
            removed = [.. gone.Where(r => r != selectedGone)];

            var now = _time.GetUtcNow();
            var newRows = new List<Row>();
            using var connection = _database.Open();
            using var transaction = connection.BeginTransaction();
            var saved = new List<string>();
            try
            {
                foreach (var (row, server) in kept)
                {
                    Run(connection, transaction, "UPDATE servers SET definition = $definition, missing_since = NULL WHERE id = $id",
                        ("$definition", JsonSerializer.Serialize(Stored.From(server), Json)), ("$id", row.Profile.Id));
                }

                var position = Rows.Count == 0 ? 0 : Rows.Max(r => r.Position);
                foreach (var server in fresh)
                {
                    var id = "srv-" + Guid.NewGuid().ToString("N");
                    position++;
                    Save(saved, SecretKey(id), SecretText(server));
                    Run(connection, transaction,
                        "INSERT INTO servers (id, subscription_id, position, definition, created_at) "
                        + "VALUES ($id, $group, $position, $definition, $at)",
                        ("$id", id), ("$group", subscriptionId), ("$position", position),
                        ("$definition", JsonSerializer.Serialize(Stored.From(server), Json)), ("$at", Text(now)));
                    newRows.Add(new Row(ToProfile(id, Stored.From(server), subscriptionId, null, null, false, null), position, Endpoint(server), server.Name));
                }

                foreach (var row in removed)
                {
                    Run(connection, transaction, "DELETE FROM servers WHERE id = $id", ("$id", row.Profile.Id));
                }

                if (selectedGone is { Profile.MissingSince: null })
                {
                    Run(connection, transaction, "UPDATE servers SET missing_since = $at WHERE id = $id", ("$at", Text(now)), ("$id", selectedGone.Profile.Id));
                }

                Run(connection, transaction,
                    "UPDATE subscriptions SET updated_at = $at, last_attempt_at = $at, last_failure = NULL, last_status = NULL WHERE id = $id",
                    ("$at", Text(now)), ("$id", subscriptionId));
                transaction.Commit();
            }
            catch
            {
                saved.ForEach(_secrets.Delete);
                throw;
            }

            foreach (var (row, server) in kept)
            {
                var profile = ToProfile(row.Profile.Id, Stored.From(server), subscriptionId, row.CustomName, row.Profile.LatencyMs,
                    row.Profile.IsFavorite, row.Profile.LastUsedAt, exitIp: row.Profile.ExitIp) with
                {
                    LatencyFailure = row.Profile.LatencyFailure,
                    LatencyDiagnostic = row.Profile.LatencyDiagnostic,
                    LatencyCheckedAt = row.Profile.LatencyCheckedAt,
                    IsMeasuringLatency = row.Profile.IsMeasuringLatency,
                    IsLatencyStale = true,
                    LatencyRoute = row.Profile.LatencyRoute,
                    LastSuccessfulLatencyMs = row.Profile.LastSuccessfulLatencyMs,
                    LastSuccessfulLatencyAt = row.Profile.LastSuccessfulLatencyAt,
                };
                Replace(row with { Profile = profile, Endpoint = Endpoint(server), LinkName = server.Name });
            }

            Rows.RemoveAll(removed.Contains);
            Rows.AddRange(newRows);
            if (selectedGone is not null)
            {
                Replace(selectedGone with { Profile = selectedGone.Profile with { MissingSince = selectedGone.Profile.MissingSince ?? now } });
            }

            Groups[index] = Groups[index] with { UpdatedAt = now, LastAttemptAt = now, LastFailure = null, LastStatusCode = null };
            var change = selectedGone is null ? SelectedServerChange.None
                : servers.Any(s => s.Name == selectedGone.LinkName) ? SelectedServerChange.Changed
                : SelectedServerChange.Missing;
            result = new SubscriptionUpdate(fresh.Count, removed.Count, kept.Count, change);
        }

        // Секреты удаленных — после записи в базу: сбой базы не оставит серверов без ключей.
        removed.ForEach(r => _secrets.Delete(SecretKey(r.Profile.Id)));
        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public void MarkUpdateFailed(string subscriptionId, DownloadFailure failure, int? statusCode = null)
    {
        lock (_gate)
        {
            var index = Groups.FindIndex(s => s.Id == subscriptionId);
            if (index < 0)
            {
                return;
            }

            var now = _time.GetUtcNow();
            Execute("UPDATE subscriptions SET last_attempt_at = $at, last_failure = $failure, last_status = $status WHERE id = $id",
                ("$at", Text(now)), ("$failure", failure.ToString()), ("$status", statusCode), ("$id", subscriptionId));
            Groups[index] = Groups[index] with { LastAttemptAt = now, LastFailure = failure, LastStatusCode = statusCode };
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void EditSubscription(string subscriptionId, string name, Uri? newUrl = null)
    {
        lock (_gate)
        {
            var index = Groups.FindIndex(s => s.Id == subscriptionId);
            if (index < 0)
            {
                return;
            }

            var subscription = Groups[index];
            var trimmed = name?.Trim() is { Length: > 0 } n ? n : subscription.Name;
            if (newUrl is not null)
            {
                if (!_secrets.IsAvailable)
                {
                    throw new InvalidOperationException($"{_secrets.Name} недоступно: адрес подписки сохранить нельзя");
                }

                _secrets.Save(SubscriptionKey(subscriptionId), newUrl.ToString());
                subscription = subscription with
                {
                    Address = SubscriptionAddress.Mask(newUrl),
                    LastAttemptAt = null,
                    LastFailure = null,
                    LastStatusCode = null,
                };
            }

            subscription = subscription with { Name = trimmed };
            Execute("UPDATE subscriptions SET name = $name, address = $address, last_attempt_at = $attempt, last_failure = $failure, "
                + "last_status = $status WHERE id = $id",
                ("$name", subscription.Name), ("$address", subscription.Address),
                ("$attempt", subscription.LastAttemptAt is { } at ? Text(at) : null),
                ("$failure", subscription.LastFailure?.ToString()), ("$status", subscription.LastStatusCode), ("$id", subscriptionId));
            Groups[index] = subscription;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void RemoveSubscription(string? subscriptionId)
    {
        List<Row> rows;
        lock (_gate)
        {
            rows = [.. Rows.Where(r => r.Profile.SubscriptionId == subscriptionId)];
            var hasGroup = subscriptionId is not null && Groups.Exists(s => s.Id == subscriptionId);
            if (rows.Count == 0 && !hasGroup)
            {
                return;
            }

            var selectedInside = rows.Exists(r => r.Profile.Id == _selectedId);
            using var connection = _database.Open();
            using var transaction = connection.BeginTransaction();
            foreach (var row in rows)
            {
                Run(connection, transaction, "DELETE FROM servers WHERE id = $id", ("$id", row.Profile.Id));
            }

            if (hasGroup)
            {
                Run(connection, transaction, "DELETE FROM subscriptions WHERE id = $id", ("$id", subscriptionId));
            }

            if (selectedInside)
            {
                Run(connection, transaction, "DELETE FROM settings WHERE key = $key", ("$key", SelectedKey));
            }

            transaction.Commit();
            Rows.RemoveAll(rows.Contains);
            Groups.RemoveAll(s => s.Id == subscriptionId);
            if (selectedInside)
            {
                _selectedId = null;
            }
        }

        rows.ForEach(r => _secrets.Delete(SecretKey(r.Profile.Id)));
        if (subscriptionId is not null)
        {
            _secrets.Delete(SubscriptionKey(subscriptionId));
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ── Резервная копия ──────────────────────────────────────────────────────

    public IReadOnlyList<SavedGroup> Snapshot()
    {
        List<Row> rows;
        List<ServerSubscription> groups;
        string? selected;
        var definitions = new Dictionary<string, Stored>(StringComparer.Ordinal);
        lock (_gate)
        {
            rows = [.. Rows];
            groups = [.. Groups];
            selected = _selectedId;
            using var connection = _database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT id, definition FROM servers";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                definitions[reader.GetString(0)] = JsonSerializer.Deserialize<Stored>(reader.GetString(1), Json)!;
            }
        }

        // «Мои серверы» — первыми, дальше группы в своем порядке.
        return [.. new string?[] { null }.Concat(groups.Select(g => g.Id))
            .Select(id => new SavedGroup(
                id is null ? null : groups.Single(g => g.Id == id).Name,
                id is null ? null : SubscriptionUrl(id),
                [.. rows.Where(r => r.Profile.SubscriptionId == id).Select(r => new SavedServer(
                    definitions[r.Profile.Id].ToDefinition(Credentials(r.Profile.Id)), r.CustomName, r.Profile.IsFavorite, r.Profile.Id == selected))]))
            .Where(g => g.Name is not null || g.Servers.Count > 0)];
    }

    public RestoreOutcome Restore(IReadOnlyList<SavedGroup> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        if (groups.Any(group => group.SubscriptionUrl is { } url
            && url.AbsolutePath.StartsWith("/sub/entry/", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Копия содержит снятую SOCKS5-цепочку. Получите обычную ссылку на VPS или мост на сайте");
        }
        if (!_secrets.IsAvailable)
        {
            throw new InvalidOperationException($"{_secrets.Name} недоступно: серверы с секретами восстановить нельзя");
        }

        var restored = 0;
        var withoutKeys = 0;
        lock (_gate)
        {
            // Копия без ключей не дает права угадать учетные данные по адресу или названию. Два разных набора
            // доступа с одинаковыми несекретными настройками — неоднозначность: такой сервер пропускается.
            var local = new Dictionary<string, string?>(StringComparer.Ordinal);
            using (var lookup = _database.Open())
            {
                foreach (var row in Rows)
                {
                    if (_secrets.Read(SecretKey(row.Profile.Id)) is not { } secret)
                    {
                        continue;
                    }

                    using var query = lookup.CreateCommand();
                    query.CommandText = "SELECT definition FROM servers WHERE id = $id";
                    query.Parameters.AddWithValue("$id", row.Profile.Id);
                    if (query.ExecuteScalar() is not string json)
                    {
                        continue;
                    }

                    var stored = JsonSerializer.Deserialize<Stored>(json, Json)!;
                    var identity = RestoreIdentity(stored);
                    if (!local.TryAdd(identity, secret) && local[identity] != secret)
                    {
                        local[identity] = null;
                    }
                }
            }

            var oldKeys = Rows.Select(r => SecretKey(r.Profile.Id)).Concat(Groups.Select(g => SubscriptionKey(g.Id))).ToList();
            var now = _time.GetUtcNow();
            var newRows = new List<Row>();
            var newGroups = new List<ServerSubscription>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? select = null;
            var saved = new List<string>();
            using var connection = _database.Open();
            using var transaction = connection.BeginTransaction();
            try
            {
                Run(connection, transaction, "DELETE FROM servers");
                Run(connection, transaction, "DELETE FROM subscriptions");
                Run(connection, transaction, "DELETE FROM settings WHERE key = $key", ("$key", SelectedKey));
                foreach (var group in groups)
                {
                    string? groupId = null;
                    if (!string.IsNullOrWhiteSpace(group.Name))
                    {
                        groupId = "sub-" + Guid.NewGuid().ToString("N");
                        var address = group.SubscriptionUrl is null ? null : SubscriptionAddress.Mask(group.SubscriptionUrl);
                        if (group.SubscriptionUrl is not null)
                        {
                            Save(saved, SubscriptionKey(groupId), group.SubscriptionUrl.ToString());
                        }

                        Run(connection, transaction,
                            "INSERT INTO subscriptions (id, name, position, updated_at, created_at, address) VALUES ($id, $name, $position, $updated, $at, $address)",
                            ("$id", groupId), ("$name", group.Name.Trim()), ("$position", newGroups.Count + 1),
                            ("$updated", address is null ? Text(now) : null), ("$at", Text(now)), ("$address", address));
                        newGroups.Add(new ServerSubscription(groupId, group.Name.Trim(), address is null ? now : null, address));
                    }

                    foreach (var server in group.Servers)
                    {
                        var definition = server.Definition;
                        var endpoint = Endpoint(definition);
                        var secret = definition.Credentials != new ServerCredentials()
                            ? SecretText(definition)
                            : local.GetValueOrDefault(RestoreIdentity(Stored.From(definition)));
                        if (secret is null)
                        {
                            withoutKeys++;
                            continue;
                        }

                        if (!seen.Add(endpoint + "|" + secret))
                        {
                            continue;
                        }

                        var id = "srv-" + Guid.NewGuid().ToString("N");
                        var position = newRows.Count + 1;
                        var customName = server.CustomName?.Trim() is { Length: > 0 } name ? name : null;
                        Save(saved, SecretKey(id), secret);
                        Run(connection, transaction,
                            "INSERT INTO servers (id, subscription_id, position, definition, custom_name, is_favorite, created_at) "
                            + "VALUES ($id, $group, $position, $definition, $custom, $favorite, $at)",
                            ("$id", id), ("$group", groupId), ("$position", position),
                            ("$definition", JsonSerializer.Serialize(Stored.From(definition), Json)), ("$custom", customName),
                            ("$favorite", server.IsFavorite ? 1 : 0), ("$at", Text(now)));
                        newRows.Add(new Row(ToProfile(id, Stored.From(definition), groupId, customName, null, server.IsFavorite, null),
                            position, endpoint, definition.Name, customName));
                        if (server.IsSelected)
                        {
                            select = id;
                        }

                        restored++;
                    }
                }

                if (select is not null)
                {
                    Run(connection, transaction, "INSERT INTO settings (key, value) VALUES ($key, $value)", ("$key", SelectedKey), ("$value", select));
                }

                transaction.Commit();
            }
            catch
            {
                saved.ForEach(_secrets.Delete);
                throw;
            }

            oldKeys.ForEach(_secrets.Delete);
            _rows = newRows;
            _subscriptions = newGroups;
            _selectedId = select;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return new RestoreOutcome(restored, withoutKeys);
    }

    // ── Хранение ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Сервер в памяти: то, что видит интерфейс, порядок, адрес для поиска дублей, название из
    /// ссылки и свое название пользователя (оно переживает обновление подписки).
    /// </summary>
    private sealed record Row(ServerProfile Profile, long Position, string Endpoint, string LinkName, string? CustomName = null);

    /// <summary>Описание сервера в базе — все, кроме секретной части.</summary>
    private sealed record Stored(
        string Name, string Country, ProxyProtocol Protocol, string Host, int Port,
        TransportOptions Transport, SecurityOptions Security, ProtocolOptions Options)
    {
        public static Stored From(ServerDefinition s) =>
            new(s.Name, s.CountryCode, s.Protocol, s.Host, s.Port, s.Transport with { ExtraJson = null }, s.Security, s.Options);

        public ServerDefinition ToDefinition(ServerCredentials credentials) =>
            new(Name, Country, Protocol, Host, Port, Transport with { ExtraJson = credentials.TransportExtraJson ?? Transport.ExtraJson },
                Security, Options, credentials with { TransportExtraJson = null });
    }

    private List<Row> Rows
    {
        get
        {
            EnsureLoaded();
            return _rows!;
        }
    }

    private List<ServerSubscription> Groups
    {
        get
        {
            EnsureLoaded();
            return _subscriptions!;
        }
    }

    private void EnsureLoaded()
    {
        if (_rows is not null)
        {
            return;
        }

        using var connection = _database.Open();
        _subscriptions = [];
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id, name, updated_at, address, last_attempt_at, last_failure, last_status "
                + "FROM subscriptions ORDER BY position";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                _subscriptions.Add(new ServerSubscription(
                    reader.GetString(0),
                    reader.GetString(1),
                    Time(reader, 2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    Time(reader, 4),
                    reader.IsDBNull(5) ? null : Enum.TryParse<DownloadFailure>(reader.GetString(5), out var failure) ? failure : DownloadFailure.Network,
                    reader.IsDBNull(6) ? null : reader.GetInt32(6)));
            }
        }

        _rows = [];
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id, subscription_id, position, definition, custom_name, latency_ms, is_favorite, last_used_at, "
                + "missing_since, exit_ip, latency_failure, latency_diagnostic, latency_checked_at, last_success_latency_ms, last_success_latency_at FROM servers ORDER BY position";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var stored = JsonSerializer.Deserialize<Stored>(reader.GetString(3), Json)!;
                var profile = ToProfile(
                    reader.GetString(0),
                    stored,
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    reader.GetInt64(6) != 0,
                    Time(reader, 7),
                    Time(reader, 8),
                    reader.IsDBNull(9) ? null : reader.GetString(9)) with
                {
                    LatencyFailure = reader.IsDBNull(10) ? null : (LatencyFailure)reader.GetInt32(10),
                    LatencyDiagnostic = reader.IsDBNull(11) ? null : reader.GetString(11),
                    LatencyCheckedAt = Time(reader, 12),
                    IsLatencyStale = true,
                    LastSuccessfulLatencyMs = reader.IsDBNull(13) ? null : reader.GetInt32(13),
                    LastSuccessfulLatencyAt = Time(reader, 14),
                };
                _rows.Add(new Row(profile, reader.GetInt64(2), Endpoint(stored.ToDefinition(new ServerCredentials())), stored.Name,
                    reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT value FROM settings WHERE key = $key";
            command.Parameters.AddWithValue("$key", SelectedKey);
            var selected = command.ExecuteScalar() as string;
            _selectedId = _rows.Exists(r => r.Profile.Id == selected) ? selected : null;
        }

        try
        {
            BackfillAddresses(connection);
            MergeSameSubscriptions(connection);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // Список и выбор читаются без секретов. Отказ Связки ключей при необязательной миграции не должен
            // закрывать окно или стирать серверы. Следующее явное действие снова может запросить доступ.
        }
    }

    /// <summary>
    /// Подписки с одним адресом — одна группа (решение 528). До него повторно добавленная ссылка давала вторую группу с тем же
    /// названием: серверы поздних групп переходят в самую раннюю, их повторы удаляются (выбранный сервер остается), поздние
    /// группы и их адреса в хранилище ОС — удаляются. Повторов нет — ничего не пишется.
    /// </summary>
    private void MergeSameSubscriptions(SqliteConnection connection)
    {
        if (!_secrets.IsAvailable || _subscriptions!.Count < 2)
        {
            return;
        }

        // Разные маски адресов не могут обозначать одну подписку. Не читать ключи всех подписок при каждом старте:
        // на macOS это лишние системные запросы разрешения даже для простого открытия списка серверов.
        var candidates = _subscriptions.GroupBy(s => s.Address, StringComparer.Ordinal)
            .Where(g => g.Key is not null && g.Count() > 1).SelectMany(g => g).ToList();
        var addressed = candidates.Select(s => (s.Id, Url: SubscriptionUrl(s.Id))).Where(s => s.Url is not null).ToList();
        var merged = new List<string>();
        var dropped = new List<Row>();
        foreach (var (first, firstUrl) in addressed)
        {
            if (merged.Contains(first))
            {
                continue;
            }

            foreach (var (later, _) in addressed.SkipWhile(s => s.Id != first).Skip(1).Where(s => !merged.Contains(s.Id) && SubscriptionAddress.Same(firstUrl!, s.Url!)))
            {
                var keys = _rows!.Where(r => r.Profile.SubscriptionId == first).Select(r => r.Endpoint + "|" + _secrets.Read(SecretKey(r.Profile.Id))).ToHashSet(StringComparer.Ordinal);
                using var transaction = connection.BeginTransaction();
                foreach (var row in _rows!.Where(r => r.Profile.SubscriptionId == later).ToList())
                {
                    if (row.Profile.Id != _selectedId && keys.Contains(row.Endpoint + "|" + _secrets.Read(SecretKey(row.Profile.Id))))
                    {
                        Run(connection, transaction, "DELETE FROM servers WHERE id = $id", ("$id", row.Profile.Id));
                        dropped.Add(row);
                    }
                }

                Run(connection, transaction, "UPDATE servers SET subscription_id = $first WHERE subscription_id = $later", ("$first", first), ("$later", later));
                Run(connection, transaction, "DELETE FROM subscriptions WHERE id = $id", ("$id", later));
                transaction.Commit();
                merged.Add(later);
                _rows!.RemoveAll(dropped.Contains);
                for (var i = 0; i < _rows.Count; i++)
                {
                    if (_rows[i].Profile.SubscriptionId == later)
                    {
                        _rows[i] = _rows[i] with { Profile = _rows[i].Profile with { SubscriptionId = first } };
                    }
                }
            }
        }

        _subscriptions.RemoveAll(s => merged.Contains(s.Id));
        merged.ForEach(id => _secrets.Delete(SubscriptionKey(id)));
        dropped.ForEach(row => _secrets.Delete(SecretKey(row.Profile.Id)));
    }

    /// <summary>
    /// Подписки, сохраненные до миграции 0004, знают адрес только в хранилище ОС: подпись адреса
    /// берется оттуда один раз, иначе такие подписки выглядели бы как группы без адреса.
    /// </summary>
    private void BackfillAddresses(SqliteConnection connection)
    {
        if (!_secrets.IsAvailable)
        {
            return;
        }

        for (var i = 0; i < _subscriptions!.Count; i++)
        {
            var subscription = _subscriptions[i];
            if (subscription.Address is not null
                || _secrets.Read(SubscriptionKey(subscription.Id)) is not { } text
                || !Uri.TryCreate(text, UriKind.Absolute, out var url))
            {
                continue;
            }

            var address = SubscriptionAddress.Mask(url);
            Run(connection, null, "UPDATE subscriptions SET address = $address WHERE id = $id", ("$address", address), ("$id", subscription.Id));
            _subscriptions[i] = subscription with { Address = address };
        }
    }

    /// <summary>
    /// Ключи уже сохраненных серверов для поиска дублей: «адрес + данные доступа». Секреты из
    /// хранилища ОС читаются только у серверов с тем же адресом, что у новых.
    /// </summary>
    private HashSet<string> Known(IReadOnlyList<ServerDefinition> candidates, Func<Row, bool>? among = null)
    {
        var endpoints = candidates.Select(Endpoint).ToHashSet(StringComparer.Ordinal);
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Rows.Where(r => endpoints.Contains(r.Endpoint) && (among is null || among(r))))
        {
            var secret = _secrets.IsAvailable ? _secrets.Read(SecretKey(row.Profile.Id)) : null;
            known.Add(row.Endpoint + "|" + secret);
        }

        return known;
    }

    /// <summary>Сохраненные серверы по ключу (<see cref="Key"/>) среди тех, чей адрес есть в <paramref name="candidates"/>: ключ — номер.</summary>
    /// <summary>Сохраненные серверы, чью защиту может обновить импорт (не из подписки с адресом), по ключу дубля.</summary>
    private Dictionary<string, string> RenewableByKey(IReadOnlyList<ServerDefinition> candidates)
    {
        var endpoints = candidates.Select(Endpoint).ToHashSet(StringComparer.Ordinal);
        var refreshed = Subscriptions.Where(s => s.CanUpdate).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var stored = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in Rows.Where(r => endpoints.Contains(r.Endpoint)
                     && (r.Profile.SubscriptionId is null || !refreshed.Contains(r.Profile.SubscriptionId))))
        {
            var secret = _secrets.IsAvailable ? _secrets.Read(SecretKey(row.Profile.Id)) : null;
            stored.TryAdd(row.Endpoint + "|" + secret, row.Profile.Id);
        }

        return stored;
    }

    // Название и флаг пользователь меняет независимо от доступа; все остальные несекретные настройки должны совпасть.
    private static string RestoreIdentity(Stored stored) =>
        JsonSerializer.Serialize(stored with { Name = string.Empty, Country = string.Empty, Transport = stored.Transport with { ExtraJson = null } }, Json);

    // Заголовки XHTTP могут содержать данные доступа: только в защищенном конверте, не в metadata SQLite.
    private static string SecretText(ServerDefinition server) =>
        JsonSerializer.Serialize(server.Credentials with { TransportExtraJson = server.Transport.ExtraJson }, Json);

    /// <summary>Ключ сервера для поиска дублей: адрес и данные доступа.</summary>
    private static string Key(ServerDefinition s) => Endpoint(s) + "|" + SecretText(s);

    /// <summary>Выход сервера: протокол, адрес, порт и данные доступа — без транспорта и защиты.</summary>
    private static string Exit(ProxyProtocol protocol, string host, int port, string? secret) =>
        string.Join('|', protocol, host.ToLowerInvariant(), port, secret);

    /// <summary>Куда подключаться: протокол, адрес, транспорт и защита — без секретов.</summary>
    private static string Endpoint(ServerDefinition s) =>
        string.Join('|', s.Protocol, s.Host.ToLowerInvariant(), s.Port, s.Transport.Kind, s.Transport.Path,
            s.Transport.Host, s.Transport.ServiceName, s.Security.Kind, s.Security.Sni, s.Security.RealityPublicKey,
            s.Transport.Kind == TransportKind.Xhttp ? s.Transport.Mode ?? "auto" : string.Empty);

    private static ServerProfile ToProfile(
        string id, Stored stored, string? groupId, string? customName, int? latencyMs, bool isFavorite, DateTimeOffset? lastUsedAt,
        DateTimeOffset? missingSince = null, string? exitIp = null) =>
        new(id,
            customName ?? stored.Name,
            stored.Country,
            stored.Protocol,
            stored.Security.Kind,
            stored.Host,
            stored.Port,
            stored.Transport.Kind switch
            {
                TransportKind.WebSocket => "ws",
                var kind => kind.ToString().ToLowerInvariant(),
            },
            latencyMs,
            City: null,
            SubscriptionId: groupId,
            IsFavorite: isFavorite,
            LastUsedAt: lastUsedAt,
            MissingSince: missingSince,
            ExitIp: exitIp);

    private static string SecretKey(string serverId) => "server:" + serverId;

    private static string SubscriptionKey(string groupId) => "subscription:" + groupId;

    private void Save(List<string> saved, string key, string secret)
    {
        _secrets.Save(key, secret);
        saved.Add(key);
    }

    private void Replace(Row row) => Rows[Rows.FindIndex(r => r.Profile.Id == row.Profile.Id)] = row;

    private void SaveSelected(string? serverId)
    {
        if (serverId is null)
        {
            Execute("DELETE FROM settings WHERE key = $key", ("$key", SelectedKey));
        }
        else
        {
            Execute("INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                ("$key", SelectedKey), ("$value", serverId));
        }
    }

    private void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = _database.Open();
        Run(connection, null, sql, parameters);
    }

    private object? Scalar(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = _database.Open();
        using var command = Command(connection, null, sql, parameters);
        return command.ExecuteScalar();
    }

    private static void Run(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static string Text(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? Time(SqliteDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : DateTimeOffset.Parse(reader.GetString(column), CultureInfo.InvariantCulture);
}
