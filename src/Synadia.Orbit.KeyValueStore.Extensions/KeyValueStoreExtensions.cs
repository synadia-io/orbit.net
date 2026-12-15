// Copyright (c) Synadia Communications, Inc. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;
using Synadia.Orbit.KeyValueStore.Extensions.Codecs;

namespace Synadia.Orbit.KeyValueStore.Extensions;

/// <summary>
/// Provides extension methods for <see cref="INatsKVStore"/>, including per-key TTL support
/// on <c>Update</c> and <c>Put</c> operations for single-revision (<c>History = 1</c>) buckets.
/// </summary>
/// <remarks>
/// Per-key TTL on <c>Update</c> and <c>Put</c> is not an officially supported NATS KeyValueStore feature.
/// It operates outside the standard NATS KV design (which only specifies per-key TTL on <c>Create</c> and <c>Purge</c>),
/// and its API or behavior may change or be removed in the future.
/// </remarks>
public static class KeyValueStoreExtensions
{
    private const string NatsExpectedLastSubjectSequenceHeader = "Nats-Expected-Last-Subject-Sequence";
    private const string NatsTtlHeader = "Nats-TTL";
    private const int WrongLastSequenceErrCode = 10071;
    private const int WrongLastSequenceConstantErrCode = 10164;

    private static readonly ConditionalWeakTable<INatsKVStore, object> ValidatedStores = new();
    private static readonly object ValidatedMarker = new();

    /// <summary>
    /// Updates an existing entry in the bucket only if the last revision matches, setting a per-key TTL.
    /// </summary>
    /// <typeparam name="T">The serialized value type.</typeparam>
    /// <param name="store">The KV store.</param>
    /// <param name="key">The key of the entry.</param>
    /// <param name="value">The value of the entry.</param>
    /// <param name="revision">The expected last revision number of the entry.</param>
    /// <param name="ttl">
    /// The time to live for the entry. Must be at least 1 second, <see cref="TimeSpan.Zero"/> to omit the
    /// per-key TTL header, or <see cref="TimeSpan.MaxValue"/> for a key that never expires.
    /// </param>
    /// <param name="serializer">Optional serializer for the message type.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the API call.</param>
    /// <returns>The new revision number of the entry.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="store"/> is <c>null</c>.</exception>
    /// <exception cref="NatsKVWrongLastRevisionException">Thrown when <paramref name="revision"/> does not match the current revision of the key.</exception>
    /// <exception cref="NatsKVException">
    /// Thrown when <paramref name="key"/> or <paramref name="ttl"/> is invalid, when the bucket does not have
    /// <see cref="NatsKVConfig.LimitMarkerTTL"/> enabled, or when the bucket's <see cref="NatsKVConfig.History"/> is not <c>1</c>.
    /// </exception>
    /// <exception cref="NatsJSApiException">Thrown when the JetStream server responds with an API error.</exception>
    /// <exception cref="NatsJSDuplicateMessageException">Thrown when the server detects a duplicate message.</exception>
    /// <remarks>
    /// <para>
    /// This method is not an officially supported NATS KeyValueStore function. It operates outside the standard
    /// NATS KV design (which only specifies per-key TTL on <c>Create</c> and <c>Purge</c>), and its API or behavior
    /// may change or be removed in the future.
    /// </para>
    /// <para>
    /// Per-key TTL updates require NATS Server 2.11 or later, a bucket configured with
    /// <see cref="NatsKVConfig.LimitMarkerTTL"/> enabled, and <see cref="NatsKVConfig.History"/> equal to <c>1</c>.
    /// </para>
    /// <para>
    /// Restricting this operation to <c>History = 1</c> avoids resurfacing older historical revisions when
    /// the latest revision expires. On the first TTL write for a given <see cref="INatsKVStore"/> instance,
    /// the bucket status is queried once to verify both constraints and cached for the lifetime of that store instance.
    /// </para>
    /// <para>
    /// If <paramref name="ttl"/> is <see cref="TimeSpan.Zero"/>, no <c>Nats-TTL</c> header is sent and the call
    /// delegates directly to <see cref="INatsKVStore.UpdateAsync{T}"/>.
    /// </para>
    /// </remarks>
    public static ValueTask<ulong> UpdateAsync<T>(
        this INatsKVStore store,
        string key,
        T value,
        ulong revision,
        TimeSpan ttl,
        INatsSerialize<T>? serializer = default,
        CancellationToken cancellationToken = default)
    {
        if (store == null)
        {
            throw new ArgumentNullException(nameof(store));
        }

        if (ttl == TimeSpan.Zero)
        {
            return store.UpdateAsync(key, value, revision, serializer, cancellationToken);
        }

        return WriteOrThrowAsync(store, key, value, revision, ttl, serializer, cancellationToken);
    }

    /// <summary>
    /// Tries to update an existing entry in the bucket only if the last revision matches, setting a per-key TTL.
    /// </summary>
    /// <typeparam name="T">The serialized value type.</typeparam>
    /// <param name="store">The KV store.</param>
    /// <param name="key">The key of the entry.</param>
    /// <param name="value">The value of the entry.</param>
    /// <param name="revision">The expected last revision number of the entry.</param>
    /// <param name="ttl">
    /// The time to live for the entry. Must be at least 1 second, <see cref="TimeSpan.Zero"/> to omit the
    /// per-key TTL header, or <see cref="TimeSpan.MaxValue"/> for a key that never expires.
    /// </param>
    /// <param name="serializer">Optional serializer for the message type.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the API call.</param>
    /// <returns>A <see cref="NatsResult{T}"/> containing the new revision number or the error that occurred.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="store"/> is <c>null</c>.</exception>
    /// <remarks>
    /// <para>
    /// This method is not an officially supported NATS KeyValueStore function. It operates outside the standard
    /// NATS KV design (which only specifies per-key TTL on <c>Create</c> and <c>Purge</c>), and its API or behavior
    /// may change or be removed in the future.
    /// </para>
    /// <para>
    /// Use this method to avoid exceptions for expected failures such as revision mismatches or bucket validation errors.
    /// Requires NATS Server 2.11 or later, <see cref="NatsKVConfig.LimitMarkerTTL"/> enabled, and
    /// <see cref="NatsKVConfig.History"/> equal to <c>1</c>.
    /// </para>
    /// <para>
    /// If <paramref name="ttl"/> is <see cref="TimeSpan.Zero"/>, no <c>Nats-TTL</c> header is sent and the call
    /// delegates directly to <see cref="INatsKVStore.TryUpdateAsync{T}"/>.
    /// </para>
    /// </remarks>
    public static ValueTask<NatsResult<ulong>> TryUpdateAsync<T>(
        this INatsKVStore store,
        string key,
        T value,
        ulong revision,
        TimeSpan ttl,
        INatsSerialize<T>? serializer = default,
        CancellationToken cancellationToken = default)
    {
        if (store == null)
        {
            throw new ArgumentNullException(nameof(store));
        }

        if (ttl == TimeSpan.Zero)
        {
            return store.TryUpdateAsync(key, value, revision, serializer, cancellationToken);
        }

        return TryWriteWithTtlAsync(store, key, value, revision, ttl, serializer, cancellationToken);
    }

    /// <summary>
    /// Puts a value into the bucket using the key, setting a per-key TTL.
    /// </summary>
    /// <typeparam name="T">The serialized value type.</typeparam>
    /// <param name="store">The KV store.</param>
    /// <param name="key">The key of the entry.</param>
    /// <param name="value">The value of the entry.</param>
    /// <param name="ttl">
    /// The time to live for the entry. Must be at least 1 second, <see cref="TimeSpan.Zero"/> to omit the
    /// per-key TTL header, or <see cref="TimeSpan.MaxValue"/> for a key that never expires.
    /// </param>
    /// <param name="serializer">Optional serializer for the message type.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the API call.</param>
    /// <returns>The new revision number of the entry.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="store"/> is <c>null</c>.</exception>
    /// <exception cref="NatsKVException">
    /// Thrown when <paramref name="key"/> or <paramref name="ttl"/> is invalid, when the bucket does not have
    /// <see cref="NatsKVConfig.LimitMarkerTTL"/> enabled, or when the bucket's <see cref="NatsKVConfig.History"/> is not <c>1</c>.
    /// </exception>
    /// <exception cref="NatsJSApiException">Thrown when the JetStream server responds with an API error.</exception>
    /// <exception cref="NatsJSDuplicateMessageException">Thrown when the server detects a duplicate message.</exception>
    /// <remarks>
    /// <para>
    /// This method is not an officially supported NATS KeyValueStore function. It operates outside the standard
    /// NATS KV design (which only specifies per-key TTL on <c>Create</c> and <c>Purge</c>), and its API or behavior
    /// may change or be removed in the future.
    /// </para>
    /// <para>
    /// Per-key TTL puts require NATS Server 2.11 or later, a bucket configured with
    /// <see cref="NatsKVConfig.LimitMarkerTTL"/> enabled, and <see cref="NatsKVConfig.History"/> equal to <c>1</c>.
    /// </para>
    /// <para>
    /// Restricting this operation to <c>History = 1</c> avoids resurfacing older historical revisions when
    /// the latest revision expires. On the first TTL write for a given <see cref="INatsKVStore"/> instance,
    /// the bucket status is queried once to verify both constraints and cached for the lifetime of that store instance.
    /// </para>
    /// <para>
    /// If <paramref name="ttl"/> is <see cref="TimeSpan.Zero"/>, no <c>Nats-TTL</c> header is sent and the call
    /// delegates directly to <see cref="INatsKVStore.PutAsync{T}"/>.
    /// </para>
    /// </remarks>
    public static ValueTask<ulong> PutAsync<T>(
        this INatsKVStore store,
        string key,
        T value,
        TimeSpan ttl,
        INatsSerialize<T>? serializer = default,
        CancellationToken cancellationToken = default)
    {
        if (store == null)
        {
            throw new ArgumentNullException(nameof(store));
        }

        if (ttl == TimeSpan.Zero)
        {
            return store.PutAsync(key, value, serializer, cancellationToken);
        }

        return WriteOrThrowAsync(store, key, value, expectedRevision: null, ttl, serializer, cancellationToken);
    }

    /// <summary>
    /// Tries to put a value into the bucket using the key, setting a per-key TTL.
    /// </summary>
    /// <typeparam name="T">The serialized value type.</typeparam>
    /// <param name="store">The KV store.</param>
    /// <param name="key">The key of the entry.</param>
    /// <param name="value">The value of the entry.</param>
    /// <param name="ttl">
    /// The time to live for the entry. Must be at least 1 second, <see cref="TimeSpan.Zero"/> to omit the
    /// per-key TTL header, or <see cref="TimeSpan.MaxValue"/> for a key that never expires.
    /// </param>
    /// <param name="serializer">Optional serializer for the message type.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the API call.</param>
    /// <returns>A <see cref="NatsResult{T}"/> containing the new revision number or the error that occurred.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="store"/> is <c>null</c>.</exception>
    /// <remarks>
    /// <para>
    /// This method is not an officially supported NATS KeyValueStore function. It operates outside the standard
    /// NATS KV design (which only specifies per-key TTL on <c>Create</c> and <c>Purge</c>), and its API or behavior
    /// may change or be removed in the future.
    /// </para>
    /// <para>
    /// Use this method to avoid exceptions for expected failures such as bucket validation errors.
    /// Requires NATS Server 2.11 or later, <see cref="NatsKVConfig.LimitMarkerTTL"/> enabled, and
    /// <see cref="NatsKVConfig.History"/> equal to <c>1</c>.
    /// </para>
    /// <para>
    /// If <paramref name="ttl"/> is <see cref="TimeSpan.Zero"/>, no <c>Nats-TTL</c> header is sent and the call
    /// delegates directly to <see cref="INatsKVStore.TryPutAsync{T}"/>.
    /// </para>
    /// </remarks>
    public static ValueTask<NatsResult<ulong>> TryPutAsync<T>(
        this INatsKVStore store,
        string key,
        T value,
        TimeSpan ttl,
        INatsSerialize<T>? serializer = default,
        CancellationToken cancellationToken = default)
    {
        if (store == null)
        {
            throw new ArgumentNullException(nameof(store));
        }

        if (ttl == TimeSpan.Zero)
        {
            return store.TryPutAsync(key, value, serializer, cancellationToken);
        }

        return TryWriteWithTtlAsync(store, key, value, expectedRevision: null, ttl, serializer, cancellationToken);
    }

    private static async ValueTask<ulong> WriteOrThrowAsync<T>(
        INatsKVStore store,
        string key,
        T value,
        ulong? expectedRevision,
        TimeSpan ttl,
        INatsSerialize<T>? serializer,
        CancellationToken cancellationToken)
    {
        var result = await TryWriteWithTtlAsync(store, key, value, expectedRevision, ttl, serializer, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            ExceptionDispatchInfo.Capture(result.Error).Throw();
        }

        return result.Value;
    }

    private static async ValueTask<NatsResult<ulong>> TryWriteWithTtlAsync<T>(
        INatsKVStore store,
        string key,
        T value,
        ulong? expectedRevision,
        TimeSpan ttl,
        INatsSerialize<T>? serializer,
        CancellationToken cancellationToken)
    {
        if (ttl < TimeSpan.FromSeconds(1))
        {
            return new NatsResult<ulong>(new NatsKVException("Invalid TTL: must be at least 1 second, TimeSpan.Zero, or TimeSpan.MaxValue"));
        }

        INatsKVStore targetStore;
        string encodedKey;
        if (store is NatsKVCodecStore codecStore)
        {
            targetStore = codecStore.Unwrap(key, out encodedKey);
        }
        else
        {
            targetStore = store;
            encodedKey = key;
        }

        var keyValidation = NatsKVStore.IsValidKey(encodedKey);
        if (!keyValidation.Success)
        {
            return new NatsResult<ulong>(keyValidation.Error);
        }

        if (!ValidatedStores.TryGetValue(targetStore, out _))
        {
            NatsKVStatus status;
            try
            {
                status = await targetStore.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (NatsException ex)
            {
                return new NatsResult<ulong>(ex);
            }

            if (status.LimitMarkerTTL <= TimeSpan.Zero || !status.Info.Config.AllowMsgTTL)
            {
                return new NatsResult<ulong>(new NatsKVException("This store does not support TTL"));
            }

            var history = status.Info.Config.MaxMsgsPerSubject;
            if (history != 1)
            {
                return new NatsResult<ulong>(new NatsKVException($"Per-key TTL is only supported on buckets with History = 1 (current History = {history})"));
            }

            _ = ValidatedStores.GetValue(targetStore, static _ => ValidatedMarker);
        }

        var headers = new NatsHeaders();
        if (expectedRevision.HasValue)
        {
            headers.Add(NatsExpectedLastSubjectSequenceHeader, expectedRevision.Value.ToString(CultureInfo.InvariantCulture));
        }

        headers.Add(NatsTtlHeader, ToTtlString(ttl));

        var ackResult = await targetStore.JetStreamContext.TryPublishAsync(
            subject: $"$KV.{targetStore.Bucket}.{encodedKey}",
            data: value,
            serializer: serializer,
            opts: null,
            headers: headers,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!ackResult.Success)
        {
            return new NatsResult<ulong>(ackResult.Error);
        }

        var ack = ackResult.Value;

        if (expectedRevision.HasValue
            && ack.Error is { Code: 400, ErrCode: WrongLastSequenceErrCode or WrongLastSequenceConstantErrCode, Description: { } description }
            && description.StartsWith("wrong last sequence", StringComparison.OrdinalIgnoreCase))
        {
            return new NatsResult<ulong>(new NatsKVWrongLastRevisionException(ack.Error));
        }

        if (ack.Error is not null)
        {
            return new NatsResult<ulong>(new NatsJSApiException(ack.Error));
        }

        if (ack.Duplicate)
        {
            return new NatsResult<ulong>(new NatsJSDuplicateMessageException(ack.Seq));
        }

        return new NatsResult<ulong>(ack.Seq);
    }

    private static string ToTtlString(TimeSpan ttl) =>
        ttl == TimeSpan.MaxValue
            ? "never"
            : ((long)ttl.TotalSeconds).ToString(CultureInfo.InvariantCulture) + "s";
}
