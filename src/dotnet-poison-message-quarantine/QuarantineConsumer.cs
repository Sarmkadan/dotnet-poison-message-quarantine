namespace PoisonMessageQuarantine;

/// <summary>Result of handling one message through the quarantine decorator.</summary>
public enum ConsumeOutcome
{
    /// <summary>The handler completed.</summary>
    Succeeded,

    /// <summary>A transient failure; the transport should redeliver the message.</summary>
    Retry,

    /// <summary>The message was written to the quarantine store and should be acknowledged.</summary>
    Quarantined,

    /// <summary>
    /// The handler failed permanently but the quarantine store rejected the write. The message is not stored and
    /// the transport should redeliver it, the same as <see cref="Retry"/>.
    /// </summary>
    StoreFailed,
}

/// <summary>
/// Details of a decorated handler invocation. <see cref="Exception"/> is the handler failure, if any;
/// <see cref="StoreException"/> is set only when the outcome is <see cref="ConsumeOutcome.StoreFailed"/>.
/// </summary>
public sealed record ConsumeResult(ConsumeOutcome Outcome, int Attempts, FailureKind? Kind = null, string? Fingerprint = null, Exception? Exception = null, Exception? StoreException = null);

/// <summary>Options for <see cref="QuarantineConsumer.ConsumeWithQuarantine"/>.</summary>
public sealed class QuarantineOptions
{
    /// <summary>Creates options for the given store.</summary>
    public QuarantineOptions(IQuarantineStore store)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Gets the store receiving quarantined messages.</summary>
    public IQuarantineStore Store { get; }

    /// <summary>Gets or sets the classifier.</summary>
    public FailureClassifier Classifier { get; set; } = FailureClassifier.CreateDefault();

    /// <summary>
    /// Gets or sets whether transient failures are retried inside the decorator (true) or handed back
    /// to the transport as <see cref="ConsumeOutcome.Retry"/> (false).
    /// </summary>
    public bool RetryInProcess { get; set; } = true;

    /// <summary>
    /// Gets or sets the delay before the retry that follows a transient failure. The argument is the 1-based
    /// attempt number that just failed, so a message delivered with <c>DeliveryAttempt = 3</c> first calls it with 3.
    /// </summary>
    /// <remarks>Called only when <see cref="RetryInProcess"/> is true. A zero or negative delay skips the wait.</remarks>
    public Func<int, TimeSpan> RetryDelay { get; set; } = _ => TimeSpan.Zero;

    /// <summary>Gets or sets the clock.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>Gets or sets optional metrics.</summary>
    public QuarantineMetrics? Metrics { get; set; }
}

/// <summary>Decorator that adds failure classification and quarantine to any message handler.</summary>
public static class QuarantineConsumer
{
    /// <summary>
    /// Wraps a handler. Transient failures are retried (or returned for redelivery); permanent and poison
    /// failures are written to the store, grouped by exception fingerprint. Cancellation requested through
    /// the supplied token is never quarantined and propagates to the caller.
    /// </summary>
    public static Func<IMessageEnvelope, CancellationToken, Task<ConsumeResult>> ConsumeWithQuarantine(
        this Func<IMessageEnvelope, CancellationToken, Task> handler,
        QuarantineOptions options)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(options);
        return (envelope, ct) => HandleAsync(handler, options, envelope, ct);
    }

    private static async Task<ConsumeResult> HandleAsync(
        Func<IMessageEnvelope, CancellationToken, Task> handler,
        QuarantineOptions options,
        IMessageEnvelope envelope,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var attempt = Math.Max(1, envelope.DeliveryAttempt);
        DateTimeOffset? firstFailure = null;
        while (true)
        {
            Exception failure;
            try
            {
                await handler(envelope, ct).ConfigureAwait(false);
                options.Metrics?.RecordProcessed(envelope.Source, ConsumeOutcome.Succeeded);
                return new ConsumeResult(ConsumeOutcome.Succeeded, attempt);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // The decorator exists to catch everything the handler throws.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failure = ex;
            }

            firstFailure ??= options.TimeProvider.GetUtcNow();
            var kind = options.Classifier.Classify(failure, attempt);
            if (kind == FailureKind.Transient)
            {
                if (!options.RetryInProcess)
                {
                    options.Metrics?.RecordProcessed(envelope.Source, ConsumeOutcome.Retry);
                    return new ConsumeResult(ConsumeOutcome.Retry, attempt, kind, ExceptionFingerprint.Compute(failure), failure);
                }

                var delay = options.RetryDelay(attempt);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, options.TimeProvider, ct).ConfigureAwait(false);
                }

                attempt++;
                continue;
            }

            var fingerprint = ExceptionFingerprint.Compute(failure);
            var message = new QuarantinedMessage
            {
                MessageId = envelope.MessageId,
                Source = envelope.Source,
                Payload = envelope.Payload.ToArray(),
                Headers = new Dictionary<string, string>(envelope.Headers),
                ExceptionChain = ExceptionInfo.Capture(failure),
                Fingerprint = fingerprint,
                Kind = kind,
                Attempts = attempt,
                FirstSeen = firstFailure.Value,
                LastSeen = options.TimeProvider.GetUtcNow(),
            };
            try
            {
                await options.Store.UpsertAsync(message, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // A failing store must not stop the transport loop; the message is handed back for redelivery.
            catch (Exception storeFailure)
#pragma warning restore CA1031
            {
                options.Metrics?.RecordStoreError(envelope.Source, storeFailure);
                options.Metrics?.RecordProcessed(envelope.Source, ConsumeOutcome.StoreFailed);
                return new ConsumeResult(ConsumeOutcome.StoreFailed, attempt, kind, fingerprint, failure, storeFailure);
            }

            options.Metrics?.RecordQuarantined(envelope.Source, fingerprint, kind);
            options.Metrics?.RecordProcessed(envelope.Source, ConsumeOutcome.Quarantined);
            return new ConsumeResult(ConsumeOutcome.Quarantined, attempt, kind, fingerprint, failure);
        }
    }
}
