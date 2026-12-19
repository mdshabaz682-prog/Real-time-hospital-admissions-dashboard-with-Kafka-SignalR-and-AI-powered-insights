using System.Text.Json;
using Confluent.Kafka;
using HospitalDashboard.Api;
using HospitalDashboard.Api.Models;
using Microsoft.EntityFrameworkCore;

public record AdmissionCreated(Guid EventId, string Type, Guid AdmissionId, Guid PatientId,
    Guid BedId, Guid StaffId, DateTime AdmittedAt, DateTime OccurredAt);

public record PatientDischarged(Guid EventId, string Type, Guid AdmissionId, Guid BedId,
    Guid StaffId, DateTime DischargedAt, DateTime OccurredAt);

public record BedCleaned(Guid EventId, string Type, Guid BedId, Guid StaffId, DateTime OccurredAt);

public record BedStatusChanged(Guid EventId, string Type, Guid BedId, string Status,
    Guid AdmissionId, DateTime OccurredAt);

public record OperationFailed(Guid EventId, string Type, string Operation, Guid AdmissionId,
    string Reason, DateTime OccurredAt);

public class Worker(IServiceScopeFactory scopes, IConfiguration config, ILogger<Worker> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct) => Task.Run(() => Run(ct), ct);

    private async Task Run(CancellationToken ct)
    {
        var servers = config["Kafka:BootstrapServers"] ?? "localhost:9092";

        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = servers,
            GroupId = "bed-event-processor",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        }.WithSasl(config)).Build();

        using var producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = servers,
            Acks = Acks.All,
            EnableIdempotence = true
        }.WithSasl(config)).Build();

        consumer.Subscribe("bed-events");
        log.LogInformation("Worker listening on bed-events...");

        while (!ct.IsCancellationRequested)
        {
            ConsumeResult<string, string>? msg;
            try { msg = consumer.Consume(ct); }
            catch (OperationCanceledException) { break; }
            catch (ConsumeException ex)
            {
                log.LogError(ex, "Kafka consume error: {Reason}", ex.Error.Reason);
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            if (msg is null) continue;

            using var logScope = log.BeginScope(new Dictionary<string, object>
            {
                ["Topic"] = msg.Topic,
                ["Partition"] = msg.Partition.Value,
                ["Offset"] = msg.Offset.Value
            });

            try { await ProcessWithRetry(msg, producer, ct); }
            catch (OperationCanceledException) { break; }

            consumer.Commit(msg);
        }

        consumer.Close();
    }

    // Business-rule failures and bad payloads go straight to the DLQ.
    // Anything else (database or network trouble) is retried a few times first.
    private async Task ProcessWithRetry(ConsumeResult<string, string> msg,
        IProducer<string, string> producer, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Dispatch(msg.Message.Value, producer, ct);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when ((ex is InvalidOperationException || ex is JsonException) || attempt >= maxAttempts)
            {
                log.LogError(ex, "Event rejected after {Attempt} attempt(s), sending to bed-events.dlq", attempt);
                await SendToDlq(msg, ex, producer, ct);
                await PublishFailure(msg, ex, producer, ct);
                return;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Event failed on attempt {Attempt}/{Max}, retrying", attempt, maxAttempts);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
            }
        }
    }

    private async Task SendToDlq(ConsumeResult<string, string> msg, Exception ex,
        IProducer<string, string> producer, CancellationToken ct)
    {
        var headers = new Headers
        {
            { "error", System.Text.Encoding.UTF8.GetBytes(ex.Message) },
            { "error-type", System.Text.Encoding.UTF8.GetBytes(ex.GetType().Name) },
            { "source-topic", System.Text.Encoding.UTF8.GetBytes(msg.Topic) },
            { "source-offset", System.Text.Encoding.UTF8.GetBytes(msg.Offset.Value.ToString()) },
            { "failed-at", System.Text.Encoding.UTF8.GetBytes(DateTime.UtcNow.ToString("O")) }
        };

        try
        {
            await producer.ProduceAsync("bed-events.dlq",
                new Message<string, string> { Key = msg.Message.Key, Value = msg.Message.Value, Headers = headers }, ct);
        }
        catch (Exception dlqEx) when (dlqEx is not OperationCanceledException)
        {
            log.LogCritical(dlqEx, "Could not write failed event to bed-events.dlq; event is lost: {Value}", msg.Message.Value);
        }
    }

    // Tells the dashboard that a request was rejected, so the nurse sees why.
    private async Task PublishFailure(ConsumeResult<string, string> msg, Exception ex,
        IProducer<string, string> producer, CancellationToken ct)
    {
        try
        {
            var operation = "event";
            var admissionId = Guid.Empty;
            using (var doc = JsonDocument.Parse(msg.Message.Value))
            {
                if (doc.RootElement.TryGetProperty("Type", out var t)) operation = t.GetString() ?? operation;
                if (doc.RootElement.TryGetProperty("AdmissionId", out var a) && a.TryGetGuid(out var g)) admissionId = g;
            }

            var reason = ex is InvalidOperationException
                ? ex.Message
                : "The system could not process this request. It has been logged for review.";
            var failed = new OperationFailed(Guid.NewGuid(), "OperationFailed", operation, admissionId, reason, DateTime.UtcNow);
            await producer.ProduceAsync("bed-events.processed",
                new Message<string, string> { Key = msg.Message.Key, Value = JsonSerializer.Serialize(failed) }, ct);
        }
        catch (Exception pubEx) when (pubEx is not OperationCanceledException)
        {
            log.LogError(pubEx, "Could not publish failure notice");
        }
    }

    private async Task Dispatch(string json, IProducer<string, string> producer, CancellationToken ct)
    {
        string type;
        using (var doc = JsonDocument.Parse(json))
            type = doc.RootElement.GetProperty("Type").GetString() ?? "";

        log.LogInformation("Received {Type} event", type);

        switch (type)
        {
            case "AdmissionCreated": await HandleAdmission(json, producer, ct); break;
            case "PatientDischarged": await HandleDischarge(json, producer, ct); break;
            case "BedCleaned": await HandleBedCleaned(json, producer, ct); break;
            default: throw new InvalidOperationException($"Unknown event type '{type}'");
        }
    }

    private async Task HandleAdmission(string json, IProducer<string, string> producer, CancellationToken ct)
    {
        var evt = JsonSerializer.Deserialize<AdmissionCreated>(json)
                  ?? throw new InvalidOperationException("Could not read event");

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HospitalDashboardContext>();

        if (await db.Admissions.AnyAsync(a => a.Id == evt.AdmissionId, ct))
        {
            log.LogInformation("Already processed {Id}, skipping", evt.AdmissionId);
            return;
        }

        var bed = await db.Beds.FindAsync(new object[] { evt.BedId }, ct)
                  ?? throw new InvalidOperationException($"Bed {evt.BedId} not found");
        if (bed.Status != "Available")
            throw new InvalidOperationException($"Bed is {bed.Status}, not Available");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Admissions.Add(new Admission
        {
            Id = evt.AdmissionId,
            PatientId = evt.PatientId,
            BedId = evt.BedId,
            StaffId = evt.StaffId,
            AdmittedAt = evt.AdmittedAt,
            Status = "Admitted"
        });
        bed.Status = "Occupied";
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await Publish(producer, bed.Id, "Occupied", evt.AdmissionId, ct);
        log.LogInformation("Admission {Id} saved, bed {Bed} now Occupied", evt.AdmissionId, bed.BedNumber);
    }

    private async Task HandleDischarge(string json, IProducer<string, string> producer, CancellationToken ct)
    {
        var evt = JsonSerializer.Deserialize<PatientDischarged>(json)
                  ?? throw new InvalidOperationException("Could not read event");

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HospitalDashboardContext>();

        var admission = await db.Admissions.FindAsync(new object[] { evt.AdmissionId }, ct)
                        ?? throw new InvalidOperationException($"Admission {evt.AdmissionId} not found");

        if (admission.DischargedAt is not null)
        {
            log.LogInformation("Admission {Id} already discharged, skipping", evt.AdmissionId);
            return;
        }

        var bed = await db.Beds.FindAsync(new object[] { admission.BedId }, ct)
                  ?? throw new InvalidOperationException($"Bed {admission.BedId} not found");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        admission.DischargedAt = evt.DischargedAt;
        admission.Status = "Discharged";
        bed.Status = "Cleaning";
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await Publish(producer, bed.Id, "Cleaning", admission.Id, ct);
        log.LogInformation("Admission {Id} discharged, bed {Bed} now Cleaning", admission.Id, bed.BedNumber);
    }

    private async Task HandleBedCleaned(string json, IProducer<string, string> producer, CancellationToken ct)
    {
        var evt = JsonSerializer.Deserialize<BedCleaned>(json)
                  ?? throw new InvalidOperationException("Could not read event");

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HospitalDashboardContext>();

        var bed = await db.Beds.FindAsync(new object[] { evt.BedId }, ct)
                  ?? throw new InvalidOperationException($"Bed {evt.BedId} not found");

        if (bed.Status == "Available")
        {
            log.LogInformation("Bed {Bed} already Available, skipping", bed.BedNumber);
            return;
        }
        if (bed.Status != "Cleaning")
            throw new InvalidOperationException($"Invalid move: {bed.Status} -> Available");

        bed.Status = "Available";
        await db.SaveChangesAsync(ct);

        await Publish(producer, bed.Id, "Available", Guid.Empty, ct);
        log.LogInformation("Bed {Bed} cleaned, now Available", bed.BedNumber);
    }

    private static Task Publish(IProducer<string, string> producer, Guid bedId, string status, Guid admissionId, CancellationToken ct)
    {
        var done = new BedStatusChanged(Guid.NewGuid(), "BedStatusChanged", bedId, status, admissionId, DateTime.UtcNow);
        return producer.ProduceAsync("bed-events.processed",
            new Message<string, string> { Key = bedId.ToString(), Value = JsonSerializer.Serialize(done) }, ct);
    }
}