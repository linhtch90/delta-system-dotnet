# Third-Party Notices

Delta System depends on open-source packages managed in `Directory.Packages.props`. Each
package remains under its own license. Key runtime dependencies:

| Package | License |
| :--- | :--- |
| Microsoft.Extensions.* / Microsoft.AspNetCore.* / Microsoft.EntityFrameworkCore | MIT |
| Npgsql / Npgsql.EntityFrameworkCore.PostgreSQL | PostgreSQL License |
| StackExchange.Redis | MIT |
| Confluent.Kafka | Apache-2.0 |
| Quartz, Quartz extensions | Apache-2.0 |
| OpenTelemetry .NET packages | Apache-2.0 |
| CassandraCSharpDriver | Apache-2.0 |

Testing packages include xUnit (Apache-2.0), NSubstitute (BSD), Microsoft.NET.Test.Sdk
(MIT), coverlet.collector (MIT), and Microsoft.AspNetCore.Mvc.Testing (MIT).

Infrastructure images (PostgreSQL, Valkey, Apache Kafka, ScyllaDB, ClickHouse, Grafana,
Loki, OpenTelemetry Collector, Prometheus) are used under their respective licenses.

Delta System is an architectural and behavioral clone of Project Ariel
(https://github.com/linhtch90/ariel-system), licensed under MIT.
