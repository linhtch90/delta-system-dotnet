---
name: dotnet-batch-quartz
description: Add or modify Quartz.NET 4 batch jobs and orchestration in Delta.BatchProcessor.
---

# Adding a Batch Job

1. Model domain tables in `Domain/BatchEntities.cs` and `Data/BatchDbContext.cs`.
2. Create typed input record and `IJob<TInput>` implementation (return `ValueTask`) under
   `Services/`.
3. Use `IDbContextFactory<BatchDbContext>` inside jobs; isolate dead-letter writes in their
   own context.
4. Register the job with DI and schedule typed one-off jobs via
   `IScheduler.ScheduleJob<TJob,TInput>(input, delay, OneOffJobOptions, cancellationToken)`.
5. For recurring work, add an `IJob` wrapper plus a UTC cron trigger in `Program.cs`
   (`WithCronSchedule(cron, s => s.InTimeZone(TimeZoneInfo.Utc))`).
6. Persist progress (checkpoints, counters) in the same transaction as the chunk write and
   finalize execution metadata when all partitions finish.
7. Test through the HTTP API with SQLite and Quartz in-memory mode.
