# Quartz.NET 4 PostgreSQL schema

`Delta.BatchProcessor` uses Quartz.NET 4 with either:

- the in-memory job store (default for local development and tests), or
- the clustered PostgreSQL `AdoJobStore` (`Delta:Batch:Quartz:PersistentEnabled=true`).

Quartz schema management is deliberate:

1. **Development / first bootstrap** — set `Delta:Batch:Quartz:ProvisionSchema=true`.
   Quartz runs its official schema creation scripts for the configured PostgreSQL database.
2. **Production** — pre-provision the schema with the official Quartz.NET 4 PostgreSQL
   script for your exact Quartz version (see the `quartz` NuGet package or
   https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/job-stores.html),
   then run with `ProvisionSchema=false`. Schema upgrades should be applied as part of
   the release migration step, alongside EF Core migrations.

The service never relies on `QRTZ_*` tables for its own API state. Execution metadata lives in
`batch_job_executions` and `batch_job_partitions`; Quartz owns trigger acquisition, clustering,
retries, and durable one-off job fan-out.
