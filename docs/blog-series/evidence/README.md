# Evidence Directory

This directory stores reproducible evidence records for benchmark, profiling, and chaos
articles.

Conventions:

- One directory per experiment: `YYYY-MM-DD-short-topic/`.
- Include `README.md` generated from `../_templates/evidence-record.md`.
- Link raw logs, trace summaries, or k6 JSON outputs that belong in the repository; do not
  commit large binary dumps or secrets.
- Update the matching article footer and `last_verified` date when evidence is refreshed.
