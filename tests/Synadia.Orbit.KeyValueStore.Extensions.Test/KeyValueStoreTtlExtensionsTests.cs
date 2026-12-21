// Copyright (c) Synadia Communications, Inc. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Text;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;
using NATS.Net;
using Synadia.Orbit.KeyValueStore.Extensions.Codecs;
using Synadia.Orbit.TestUtils;

namespace Synadia.Orbit.KeyValueStore.Extensions.Test;

[Collection("nats-server")]
public class KeyValueStoreTtlExtensionsTests
{
    private readonly ITestOutputHelper _output;
    private readonly NatsServerFixture _server;

    public KeyValueStoreTtlExtensionsTests(ITestOutputHelper output, NatsServerFixture server)
    {
        _output = output;
        _server = server;
    }

    [Fact]
    public async Task UpdateAsync_with_ttl_updates_value_and_expires_with_purge_marker()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_update_ttl";
        var store = await kv.CreateStoreAsync(
            new NatsKVConfig(bucketName) { LimitMarkerTTL = TimeSpan.FromMinutes(1) },
            ct);

        var rev1 = await store.CreateAsync("lease", "v1", TimeSpan.FromSeconds(30), cancellationToken: ct);

        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var purgeObserved = new TaskCompletionSource<NatsKVEntry<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var watchTask = Task.Run(
            async () =>
            {
                await foreach (var entry in store.WatchAsync<string>("lease", cancellationToken: watchCts.Token))
                {
                    _output.WriteLine($"Watch: Key={entry.Key}, Op={entry.Operation}, Rev={entry.Revision}, Value={entry.Value}");
                    if (entry.Revision == rev1)
                    {
                        watchStarted.TrySetResult(true);
                    }
                    else if (entry.Operation == NatsKVOperation.Purge)
                    {
                        purgeObserved.TrySetResult(entry);
                        break;
                    }
                }
            },
            CancellationToken.None);

        await WaitWithCancellationAsync(watchStarted.Task, ct);

        var rev2 = await store.UpdateAsync("lease", "v2", rev1, TimeSpan.FromSeconds(2), cancellationToken: ct);
        Assert.True(rev2 > rev1);

        var updated = await store.GetEntryAsync<string>("lease", cancellationToken: ct);
        Assert.Equal("v2", updated.Value);
        Assert.Equal(rev2, updated.Revision);

        var stream = await store.JetStreamContext.GetStreamAsync($"KV_{bucketName}", cancellationToken: ct);
        var rawMsg = await stream.GetDirectAsync<string>(
            new StreamMsgGetRequest { LastBySubj = $"$KV.{bucketName}.lease" },
            cancellationToken: ct);
        Assert.Equal("2s", rawMsg.Headers?["Nats-TTL"].ToString());

        var purgeEntry = await WaitWithCancellationAsync(purgeObserved.Task, ct);
        Assert.Equal("lease", purgeEntry.Key);
        Assert.Equal(NatsKVOperation.Purge, purgeEntry.Operation);
        Assert.True(purgeEntry.Revision > rev2);

        watchCts.Cancel();
        await watchTask;

        var afterExpiry = await store.TryGetEntryAsync<string>("lease", cancellationToken: ct);
        Assert.False(afterExpiry.Success);
        Assert.IsType<NatsKVKeyDeletedException>(afterExpiry.Error);
    }

    [Fact]
    public async Task UpdateAsync_with_ttl_extends_existing_ttl()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = cts.Token;

        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_extend_ttl";
        var store = await kv.CreateStoreAsync(
            new NatsKVConfig(bucketName) { LimitMarkerTTL = TimeSpan.FromMinutes(1) },
            ct);

        var rev1 = await store.CreateAsync("lease", "v1", TimeSpan.FromSeconds(3), cancellationToken: ct);

        await Task.Delay(TimeSpan.FromSeconds(1), ct);

        var rev2 = await store.UpdateAsync("lease", "v2", rev1, TimeSpan.FromSeconds(6), cancellationToken: ct);
        Assert.True(rev2 > rev1);

        // Wait past the original 3s TTL to confirm the renewed 6s TTL kept the entry alive.
        await Task.Delay(TimeSpan.FromMilliseconds(2500), ct);

        var entry = await store.GetEntryAsync<string>("lease", cancellationToken: ct);
        Assert.Equal("v2", entry.Value);
        Assert.Equal(rev2, entry.Revision);

        // Confirm it still expires once the renewed TTL elapses.
        NatsKVEntry<string>? purgeEntry = null;
        await foreach (var watched in store.WatchAsync<string>("lease", cancellationToken: ct))
        {
            _output.WriteLine($"Watch: Key={watched.Key}, Op={watched.Operation}, Rev={watched.Revision}");
            if (watched.Operation == NatsKVOperation.Purge)
            {
                purgeEntry = watched;
                break;
            }
        }

        Assert.NotNull(purgeEntry);
        Assert.True(purgeEntry.Value.Revision > rev2);
    }

    [Fact]
    public async Task UpdateAsync_and_TryUpdateAsync_with_wrong_revision_fail_with_wrong_last_revision()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        var ct = TestContext.Current.CancellationToken;
        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_wrong_rev";
        var store = await kv.CreateStoreAsync(
            new NatsKVConfig(bucketName) { LimitMarkerTTL = TimeSpan.FromMinutes(1) },
            ct);

        var rev1 = await store.CreateAsync("k1", "v1", TimeSpan.FromSeconds(30), cancellationToken: ct);

        await Assert.ThrowsAsync<NatsKVWrongLastRevisionException>(async () =>
            await store.UpdateAsync("k1", "v2", rev1 + 100, TimeSpan.FromSeconds(30), cancellationToken: ct));

        var tryResult = await store.TryUpdateAsync("k1", "v2", rev1 + 100, TimeSpan.FromSeconds(30), cancellationToken: ct);
        Assert.False(tryResult.Success);
        Assert.IsType<NatsKVWrongLastRevisionException>(tryResult.Error);

        var entry = await store.GetEntryAsync<string>("k1", cancellationToken: ct);
        Assert.Equal("v1", entry.Value);
        Assert.Equal(rev1, entry.Revision);
    }

    [Fact]
    public async Task UpdateAsync_with_max_value_sets_never_ttl_and_survives_bucket_max_age()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_never_ttl";
        var store = await kv.CreateStoreAsync(
            new NatsKVConfig(bucketName)
            {
                MaxAge = TimeSpan.FromSeconds(2),
                LimitMarkerTTL = TimeSpan.FromMinutes(1),
            },
            ct);

        var rev1 = await store.CreateAsync("immortal", "v1", TimeSpan.FromSeconds(1), cancellationToken: ct);
        var rev2 = await store.UpdateAsync("immortal", "v2", rev1, TimeSpan.MaxValue, cancellationToken: ct);

        var stream = await store.JetStreamContext.GetStreamAsync($"KV_{bucketName}", cancellationToken: ct);
        var rawMsg = await stream.GetDirectAsync<string>(
            new StreamMsgGetRequest { LastBySubj = $"$KV.{bucketName}.immortal" },
            cancellationToken: ct);
        Assert.Equal("never", rawMsg.Headers?["Nats-TTL"].ToString());

        // Put a sibling key subject to bucket MaxAge and wait for it to expire via WatchAsync.
        await store.PutAsync("mortal", "temp", cancellationToken: ct);
        await foreach (var watched in store.WatchAsync<string>("mortal", cancellationToken: ct))
        {
            if (watched.Operation == NatsKVOperation.Purge)
            {
                break;
            }
        }

        var immortal = await store.GetEntryAsync<string>("immortal", cancellationToken: ct);
        Assert.Equal("v2", immortal.Value);
        Assert.Equal(rev2, immortal.Revision);
    }

    [Fact]
    public async Task PutAsync_and_TryPutAsync_with_ttl_create_overwrite_and_expire()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_put_ttl";
        var store = await kv.CreateStoreAsync(
            new NatsKVConfig(bucketName) { LimitMarkerTTL = TimeSpan.FromMinutes(1) },
            ct);

        var rev1 = await store.PutAsync("session", "v1", TimeSpan.FromSeconds(30), cancellationToken: ct);
        Assert.True(rev1 > 0);

        var stream = await store.JetStreamContext.GetStreamAsync($"KV_{bucketName}", cancellationToken: ct);
        var rawMsg1 = await stream.GetDirectAsync<string>(
            new StreamMsgGetRequest { LastBySubj = $"$KV.{bucketName}.session" },
            cancellationToken: ct);
        Assert.Equal("30s", rawMsg1.Headers?["Nats-TTL"].ToString());

        var tryPut = await store.TryPutAsync("session", "v2", TimeSpan.FromSeconds(2), cancellationToken: ct);
        Assert.True(tryPut.Success);
        Assert.True(tryPut.Value > rev1);

        var rawMsg2 = await stream.GetDirectAsync<string>(
            new StreamMsgGetRequest { LastBySubj = $"$KV.{bucketName}.session" },
            cancellationToken: ct);
        Assert.Equal("2s", rawMsg2.Headers?["Nats-TTL"].ToString());

        NatsKVEntry<string>? purgeEntry = null;
        await foreach (var watched in store.WatchAsync<string>("session", cancellationToken: ct))
        {
            if (watched.Operation == NatsKVOperation.Purge)
            {
                purgeEntry = watched;
                break;
            }
        }

        Assert.NotNull(purgeEntry);
        Assert.True(purgeEntry.Value.Revision > tryPut.Value);

        var afterExpiry = await store.TryGetEntryAsync<string>("session", cancellationToken: ct);
        Assert.False(afterExpiry.Success);
        Assert.IsType<NatsKVKeyDeletedException>(afterExpiry.Error);
    }

    [Fact]
    public async Task UpdateAsync_and_PutAsync_with_zero_ttl_delegate_without_ttl_header()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        var ct = TestContext.Current.CancellationToken;
        var kv = connection.CreateKeyValueStoreContext();

        // TimeSpan.Zero omits Nats-TTL, so it works even on History > 1 buckets without LimitMarkerTTL.
        var historyBucket = $"{_server.GetNextId()}_zero_ttl_history";
        var historyStore = await kv.CreateStoreAsync(new NatsKVConfig(historyBucket) { History = 5 }, ct);

        var rev1 = await historyStore.PutAsync("k1", "v1", TimeSpan.Zero, cancellationToken: ct);
        var rev2 = await historyStore.UpdateAsync("k1", "v2", rev1, TimeSpan.Zero, cancellationToken: ct);
        var tryPut = await historyStore.TryPutAsync("k1", "v3", TimeSpan.Zero, cancellationToken: ct);
        var tryUpdate = await historyStore.TryUpdateAsync("k1", "v4", tryPut.Value, TimeSpan.Zero, cancellationToken: ct);

        Assert.True(rev2 > rev1);
        Assert.True(tryPut.Success);
        Assert.True(tryUpdate.Success);

        var stream = await historyStore.JetStreamContext.GetStreamAsync($"KV_{historyBucket}", cancellationToken: ct);
        var rawMsg = await stream.GetDirectAsync<string>(
            new StreamMsgGetRequest { LastBySubj = $"$KV.{historyBucket}.k1" },
            cancellationToken: ct);
        Assert.False(rawMsg.Headers?.ContainsKey("Nats-TTL") ?? false);
    }

    [Fact]
    public async Task UpdateAsync_and_PutAsync_reject_history_greater_than_one()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        var ct = TestContext.Current.CancellationToken;
        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_history_gt_1";
        var store = await kv.CreateStoreAsync(
            new NatsKVConfig(bucketName)
            {
                History = 2,
                LimitMarkerTTL = TimeSpan.FromMinutes(1),
            },
            ct);

        var rev1 = await store.CreateAsync("k1", "v1", TimeSpan.FromSeconds(30), cancellationToken: ct);

        var updateEx = await Assert.ThrowsAsync<NatsKVException>(async () =>
            await store.UpdateAsync("k1", "v2", rev1, TimeSpan.FromSeconds(10), cancellationToken: ct));
        Assert.Contains("History = 1", updateEx.Message);

        var tryUpdate = await store.TryUpdateAsync("k1", "v2", rev1, TimeSpan.FromSeconds(10), cancellationToken: ct);
        Assert.False(tryUpdate.Success);
        Assert.IsType<NatsKVException>(tryUpdate.Error);
        Assert.Contains("History = 1", tryUpdate.Error.Message);

        var putEx = await Assert.ThrowsAsync<NatsKVException>(async () =>
            await store.PutAsync("k1", "v2", TimeSpan.FromSeconds(10), cancellationToken: ct));
        Assert.Contains("History = 1", putEx.Message);

        var tryPut = await store.TryPutAsync("k1", "v2", TimeSpan.FromSeconds(10), cancellationToken: ct);
        Assert.False(tryPut.Success);
        Assert.IsType<NatsKVException>(tryPut.Error);
        Assert.Contains("History = 1", tryPut.Error.Message);
    }

    [Fact]
    public async Task UpdateAsync_and_PutAsync_reject_bucket_without_limit_marker_ttl()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();

        var ct = TestContext.Current.CancellationToken;
        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_no_ttl";
        var store = await kv.CreateStoreAsync(bucketName, ct);

        var rev1 = await store.CreateAsync("k1", "v1", cancellationToken: ct);

        var updateEx = await Assert.ThrowsAsync<NatsKVException>(async () =>
            await store.UpdateAsync("k1", "v2", rev1, TimeSpan.FromSeconds(10), cancellationToken: ct));
        Assert.Equal("This store does not support TTL", updateEx.Message);

        var tryUpdate = await store.TryUpdateAsync("k1", "v2", rev1, TimeSpan.FromSeconds(10), cancellationToken: ct);
        Assert.False(tryUpdate.Success);
        Assert.IsType<NatsKVException>(tryUpdate.Error);
        Assert.Equal("This store does not support TTL", tryUpdate.Error.Message);

        var putEx = await Assert.ThrowsAsync<NatsKVException>(async () =>
            await store.PutAsync("k1", "v2", TimeSpan.FromSeconds(10), cancellationToken: ct));
        Assert.Equal("This store does not support TTL", putEx.Message);

        var tryPut = await store.TryPutAsync("k1", "v2", TimeSpan.FromSeconds(10), cancellationToken: ct);
        Assert.False(tryPut.Success);
        Assert.IsType<NatsKVException>(tryPut.Error);
        Assert.Equal("This store does not support TTL", tryPut.Error.Message);
    }

    [Theory]
    [InlineData(-1000)]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(500)]
    [InlineData(999)]
    public async Task UpdateAsync_and_PutAsync_reject_invalid_ttl(int milliseconds)
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        var ct = TestContext.Current.CancellationToken;
        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_invalid_ttl";
        var store = await kv.CreateStoreAsync(
            new NatsKVConfig(bucketName) { LimitMarkerTTL = TimeSpan.FromMinutes(1) },
            ct);

        var ttl = TimeSpan.FromMilliseconds(milliseconds);

        var tryUpdate = await store.TryUpdateAsync("k1", "v1", 1, ttl, cancellationToken: ct);
        Assert.False(tryUpdate.Success);
        Assert.IsType<NatsKVException>(tryUpdate.Error);

        await Assert.ThrowsAsync<NatsKVException>(async () =>
            await store.UpdateAsync("k1", "v1", 1, ttl, cancellationToken: ct));

        var tryPut = await store.TryPutAsync("k1", "v1", ttl, cancellationToken: ct);
        Assert.False(tryPut.Success);
        Assert.IsType<NatsKVException>(tryPut.Error);

        await Assert.ThrowsAsync<NatsKVException>(async () =>
            await store.PutAsync("k1", "v1", ttl, cancellationToken: ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".leading")]
    [InlineData("trailing.")]
    [InlineData("has space")]
    public async Task UpdateAsync_and_PutAsync_reject_invalid_key(string key)
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        var ct = TestContext.Current.CancellationToken;
        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_invalid_key";
        var store = await kv.CreateStoreAsync(
            new NatsKVConfig(bucketName) { LimitMarkerTTL = TimeSpan.FromMinutes(1) },
            ct);

        var ttl = TimeSpan.FromSeconds(10);

        var tryUpdate = await store.TryUpdateAsync(key, "v1", 1, ttl, cancellationToken: ct);
        Assert.False(tryUpdate.Success);
        Assert.IsType<NatsKVException>(tryUpdate.Error);

        await Assert.ThrowsAsync<NatsKVException>(async () =>
            await store.UpdateAsync(key, "v1", 1, ttl, cancellationToken: ct));

        var tryPut = await store.TryPutAsync(key, "v1", ttl, cancellationToken: ct);
        Assert.False(tryPut.Success);
        Assert.IsType<NatsKVException>(tryPut.Error);

        await Assert.ThrowsAsync<NatsKVException>(async () =>
            await store.PutAsync(key, "v1", ttl, cancellationToken: ct));
    }

    [Fact]
    public void UpdateAsync_and_PutAsync_throw_argument_null_when_store_is_null()
    {
        var ct = TestContext.Current.CancellationToken;
        INatsKVStore? store = null;

        Assert.Throws<ArgumentNullException>(() => store!.UpdateAsync("k", "v", 1, TimeSpan.FromSeconds(5), cancellationToken: ct));
        Assert.Throws<ArgumentNullException>(() => store!.TryUpdateAsync("k", "v", 1, TimeSpan.FromSeconds(5), cancellationToken: ct));
        Assert.Throws<ArgumentNullException>(() => store!.PutAsync("k", "v", TimeSpan.FromSeconds(5), cancellationToken: ct));
        Assert.Throws<ArgumentNullException>(() => store!.TryPutAsync("k", "v", TimeSpan.FromSeconds(5), cancellationToken: ct));
    }

    [Fact]
    public async Task UpdateAsync_and_PutAsync_cache_bucket_status_check_per_store_instance()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        var ct = TestContext.Current.CancellationToken;
        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_cache_status";
        var rawStore = await kv.CreateStoreAsync(
            new NatsKVConfig(bucketName) { LimitMarkerTTL = TimeSpan.FromMinutes(1) },
            ct);

        var countingStore = new CountingKVStore(rawStore);

        var rev1 = await countingStore.PutAsync("k1", "v1", TimeSpan.FromSeconds(30), cancellationToken: ct);
        var rev2 = await countingStore.UpdateAsync("k1", "v2", rev1, TimeSpan.FromSeconds(30), cancellationToken: ct);
        var tryUpdate = await countingStore.TryUpdateAsync("k1", "v3", rev2, TimeSpan.FromSeconds(30), cancellationToken: ct);
        var tryPut = await countingStore.TryPutAsync("k2", "v4", TimeSpan.FromSeconds(30), cancellationToken: ct);

        Assert.True(tryUpdate.Success);
        Assert.True(tryPut.Success);
        Assert.Equal(1, countingStore.GetStatusCount);
    }

    [Fact]
    public async Task Failed_bucket_validation_is_not_cached()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        var ct = TestContext.Current.CancellationToken;
        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_nocache_fail";
        var rawStore = await kv.CreateStoreAsync(bucketName, ct);
        var countingStore = new CountingKVStore(rawStore);

        var firstAttempt = await countingStore.TryPutAsync("k1", "v1", TimeSpan.FromSeconds(30), cancellationToken: ct);
        Assert.False(firstAttempt.Success);
        Assert.IsType<NatsKVException>(firstAttempt.Error);
        Assert.Equal(1, countingStore.GetStatusCount);

        // Enable LimitMarkerTTL on the bucket; the same store instance should re-check and now succeed.
        await kv.UpdateStoreAsync(
            new NatsKVConfig(bucketName) { LimitMarkerTTL = TimeSpan.FromMinutes(1) },
            ct);

        var secondAttempt = await countingStore.TryPutAsync("k1", "v1", TimeSpan.FromSeconds(30), cancellationToken: ct);
        Assert.True(secondAttempt.Success);
        Assert.Equal(2, countingStore.GetStatusCount);

        // Now that validation succeeded, subsequent calls reuse the cached result.
        var thirdAttempt = await countingStore.TryUpdateAsync("k1", "v2", secondAttempt.Value, TimeSpan.FromSeconds(30), cancellationToken: ct);
        Assert.True(thirdAttempt.Success);
        Assert.Equal(2, countingStore.GetStatusCount);
    }

    [Fact]
    public async Task UpdateAsync_and_PutAsync_work_transparently_with_codec_stores()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = cts.Token;

        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_codec_ttl";
        var rawStore = await kv.CreateStoreAsync(
            new NatsKVConfig(bucketName) { LimitMarkerTTL = TimeSpan.FromMinutes(1) },
            ct);

        // Test both single-wrapped (Path) and nested-wrapped (Path -> Base64) codec stores.
        var pathStore = rawStore.WithPathKeys();
        var nestedStore = rawStore.WithBase64Keys().WithPathKeys();

        const string pathKey = "/locks/order/42";
        var rev1 = await pathStore.PutAsync(pathKey, "owner-a", TimeSpan.FromSeconds(30), cancellationToken: ct);
        var rev2 = await pathStore.UpdateAsync(pathKey, "owner-a-renewed", rev1, TimeSpan.FromSeconds(2), cancellationToken: ct);
        Assert.True(rev2 > rev1);

        var pathEntry = await pathStore.GetEntryAsync<string>(pathKey, cancellationToken: ct);
        Assert.Equal(pathKey, pathEntry.Key);
        Assert.Equal("owner-a-renewed", pathEntry.Value);
        Assert.Equal(rev2, pathEntry.Revision);

        const string nestedKey = "/users/alice@example.com/session";
        var nestedRev1 = await nestedStore.PutAsync(nestedKey, "s1", TimeSpan.FromSeconds(30), cancellationToken: ct);
        var nestedRev2 = await nestedStore.UpdateAsync(nestedKey, "s2", nestedRev1, TimeSpan.FromSeconds(30), cancellationToken: ct);
        Assert.True(nestedRev2 > nestedRev1);

        var nestedEntry = await nestedStore.GetEntryAsync<string>(nestedKey, cancellationToken: ct);
        Assert.Equal(nestedKey, nestedEntry.Key);
        Assert.Equal("s2", nestedEntry.Value);
        Assert.Equal(nestedRev2, nestedEntry.Revision);

        // Verify the short-TTL path key expires and watcher decodes its key properly.
        NatsKVEntry<string>? purgeEntry = null;
        await foreach (var watched in pathStore.WatchAsync<string>(pathKey, cancellationToken: ct))
        {
            if (watched.Operation == NatsKVOperation.Purge)
            {
                purgeEntry = watched;
                break;
            }
        }

        Assert.NotNull(purgeEntry);
        Assert.Equal(pathKey, purgeEntry.Value.Key);
    }

    [Fact]
    public async Task UpdateAsync_and_PutAsync_use_custom_serializer()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _server.Url });
        await connection.ConnectRetryAsync();
        Assert.SkipUnless(connection.HasMinServerVersion(2, 11), $"Server version {connection.ServerInfo?.Version} does not support per-message TTL (requires 2.11+)");

        var ct = TestContext.Current.CancellationToken;
        var kv = connection.CreateKeyValueStoreContext();
        var bucketName = $"{_server.GetNextId()}_custom_ser";
        var store = await kv.CreateStoreAsync(
            new NatsKVConfig(bucketName) { LimitMarkerTTL = TimeSpan.FromMinutes(1) },
            ct);

        var serializer = new UpperCaseStringSerializer();

        var rev1 = await store.PutAsync("k1", "hello", TimeSpan.FromSeconds(30), serializer, ct);
        var entry1 = await store.GetEntryAsync<string>("k1", cancellationToken: ct);
        Assert.Equal("HELLO", entry1.Value);

        var rev2 = await store.UpdateAsync("k1", "world", rev1, TimeSpan.FromSeconds(30), serializer, ct);
        Assert.True(rev2 > rev1);

        var entry2 = await store.GetEntryAsync<string>("k1", cancellationToken: ct);
        Assert.Equal("WORLD", entry2.Value);
    }

    private static async Task<T> WaitWithCancellationAsync<T>(Task<T> task, CancellationToken cancellationToken)
    {
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delayTask = Task.Delay(Timeout.Infinite, delayCts.Token);
        var completed = await Task.WhenAny(task, delayTask).ConfigureAwait(false);
        if (ReferenceEquals(completed, task))
        {
            delayCts.Cancel();
            return await task.ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await task.ConfigureAwait(false);
    }

    private sealed class UpperCaseStringSerializer : INatsSerialize<string>
    {
        public void Serialize(IBufferWriter<byte> bufferWriter, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value.ToUpperInvariant());
            var span = bufferWriter.GetSpan(bytes.Length);
            bytes.CopyTo(span);
            bufferWriter.Advance(bytes.Length);
        }
    }

    private sealed class CountingKVStore : INatsKVStore
    {
        private readonly INatsKVStore _inner;
        private int _getStatusCount;

        public CountingKVStore(INatsKVStore inner) => _inner = inner;

        public int GetStatusCount => Volatile.Read(ref _getStatusCount);

        public INatsJSContext JetStreamContext => _inner.JetStreamContext;

        public string Bucket => _inner.Bucket;

        public ValueTask<ulong> PutAsync<T>(string key, T value, INatsSerialize<T>? serializer = default, CancellationToken cancellationToken = default) =>
            _inner.PutAsync(key, value, serializer, cancellationToken);

        public ValueTask<NatsResult<ulong>> TryPutAsync<T>(string key, T value, INatsSerialize<T>? serializer = default, CancellationToken cancellationToken = default) =>
            _inner.TryPutAsync(key, value, serializer, cancellationToken);

        public ValueTask<ulong> CreateAsync<T>(string key, T value, INatsSerialize<T>? serializer = default, CancellationToken cancellationToken = default) =>
            _inner.CreateAsync(key, value, serializer, cancellationToken);

        public ValueTask<ulong> CreateAsync<T>(string key, T value, TimeSpan ttl, INatsSerialize<T>? serializer = default, CancellationToken cancellationToken = default) =>
            _inner.CreateAsync(key, value, ttl, serializer, cancellationToken);

        public ValueTask<NatsResult<ulong>> TryCreateAsync<T>(string key, T value, INatsSerialize<T>? serializer = default, CancellationToken cancellationToken = default) =>
            _inner.TryCreateAsync(key, value, serializer, cancellationToken);

        public ValueTask<NatsResult<ulong>> TryCreateAsync<T>(string key, T value, TimeSpan ttl, INatsSerialize<T>? serializer = default, CancellationToken cancellationToken = default) =>
            _inner.TryCreateAsync(key, value, ttl, serializer, cancellationToken);

        public ValueTask<ulong> UpdateAsync<T>(string key, T value, ulong revision, INatsSerialize<T>? serializer = default, CancellationToken cancellationToken = default) =>
            _inner.UpdateAsync(key, value, revision, serializer, cancellationToken);

        public ValueTask<NatsResult<ulong>> TryUpdateAsync<T>(string key, T value, ulong revision, INatsSerialize<T>? serializer = default, CancellationToken cancellationToken = default) =>
            _inner.TryUpdateAsync(key, value, revision, serializer, cancellationToken);

        public ValueTask DeleteAsync(string key, NatsKVDeleteOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.DeleteAsync(key, opts, cancellationToken);

        public ValueTask<NatsResult> TryDeleteAsync(string key, NatsKVDeleteOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.TryDeleteAsync(key, opts, cancellationToken);

        public ValueTask PurgeAsync(string key, NatsKVDeleteOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.PurgeAsync(key, opts, cancellationToken);

        public ValueTask PurgeAsync(string key, TimeSpan ttl, NatsKVDeleteOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.PurgeAsync(key, ttl, opts, cancellationToken);

        public ValueTask<NatsResult> TryPurgeAsync(string key, NatsKVDeleteOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.TryPurgeAsync(key, opts, cancellationToken);

        public ValueTask<NatsResult> TryPurgeAsync(string key, TimeSpan ttl, NatsKVDeleteOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.TryPurgeAsync(key, ttl, opts, cancellationToken);

        public ValueTask<NatsKVEntry<T>> GetEntryAsync<T>(string key, ulong revision = default, INatsDeserialize<T>? serializer = default, CancellationToken cancellationToken = default) =>
            _inner.GetEntryAsync<T>(key, revision, serializer, cancellationToken);

        public ValueTask<NatsResult<NatsKVEntry<T>>> TryGetEntryAsync<T>(string key, ulong revision = default, INatsDeserialize<T>? serializer = default, CancellationToken cancellationToken = default) =>
            _inner.TryGetEntryAsync<T>(key, revision, serializer, cancellationToken);

        public IAsyncEnumerable<NatsKVEntry<T>> WatchAsync<T>(string key, INatsDeserialize<T>? serializer = default, NatsKVWatchOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.WatchAsync<T>(key, serializer, opts, cancellationToken);

        public IAsyncEnumerable<NatsKVEntry<T>> WatchAsync<T>(IEnumerable<string> keys, INatsDeserialize<T>? serializer = default, NatsKVWatchOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.WatchAsync<T>(keys, serializer, opts, cancellationToken);

        public IAsyncEnumerable<NatsKVEntry<T>> WatchAsync<T>(INatsDeserialize<T>? serializer = default, NatsKVWatchOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.WatchAsync<T>(serializer, opts, cancellationToken);

        public IAsyncEnumerable<NatsKVEntry<T>> HistoryAsync<T>(string key, INatsDeserialize<T>? serializer = default, NatsKVWatchOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.HistoryAsync<T>(key, serializer, opts, cancellationToken);

        public ValueTask<NatsKVStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _getStatusCount);
            return _inner.GetStatusAsync(cancellationToken);
        }

        public ValueTask PurgeDeletesAsync(NatsKVPurgeOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.PurgeDeletesAsync(opts, cancellationToken);

        public IAsyncEnumerable<string> GetKeysAsync(NatsKVWatchOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.GetKeysAsync(opts, cancellationToken);

        public IAsyncEnumerable<string> GetKeysAsync(IEnumerable<string> filters, NatsKVWatchOpts? opts = default, CancellationToken cancellationToken = default) =>
            _inner.GetKeysAsync(filters, opts, cancellationToken);
    }
}
