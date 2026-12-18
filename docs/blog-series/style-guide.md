# Editorial Style Guide

Published articles must read as a standalone explanation of Delta System and its engineering
decisions. Avoid product marketing, hype, and unexplained performance claims.

## Voice

- Technical, direct, and evidence-first.
- Explain the problem before the implementation.
- State trade-offs and limits; do not imply a pattern is universally best.
- Use second person sparingly; focus on what the system does and why.

## Required structure

1. Frontmatter metadata (see `_templates/article.md`).
2. Problem scenario and TL;DR.
3. Diagram or mental model before code.
4. Implementation walkthrough with links to real files.
5. Trade-offs, failure modes, and operational notes.
6. “Prove it” evidence box with runnable commands and observed results.
7. Design-defense questions or exercise.
8. Series navigation and verification footer.

## Metadata rules

- One directory per series; `series:` must match the directory name.
- `(series, part)` must be unique.
- `status`: `draft`, `review`, `published`, or `planned`.
- `level`: `beginner`, `intermediate`, `advanced`, or `staff`.
- `devto_tags`: exactly four lowercase alphanumeric tags.
- `code_refs` and `tests`: repository-relative paths that must exist.
- `last_verified`: ISO date (`YYYY-MM-DD`); update whenever code or benchmarks change.

## Code and links

- Link to source files and line-level symbols; do not paste entire classes.
- Keep code excerpts minimal and compilable in context.
- Use relative Markdown links; every link must resolve in the repository.
- Never include secrets, real credentials, or customer data.

## Diagrams

- Source is PlantUML (`*.puml`); commit both `.puml` and rendered `.svg`.
- Render with `plantuml -tsvg -nometadata`.
- Provide meaningful alt text in Markdown image syntax.
- Reuse `docs/architecture/` diagrams where they answer the question.

## Evidence rules

- Performance and chaos claims require an evidence record following
  `_templates/evidence-record.md`.
- Record SDK version, commit SHA, hardware/OS, command, warmup, sample size, and raw artifact
  paths.
- Do not put volatile throughput numbers in titles.
- Scope claims to the recorded environment; state what the experiment does not prove.

## Naming

- Series directories: `series-N-kebab-case-name`.
- Articles: `part-NN-kebab-case-title.md`.
- Series titles avoid abbreviations readers must decode.

## Review gates

1. Technical accuracy against current `main`.
2. Evidence reproducibility check.
3. Editorial review for structure, clarity, and duplication.
4. Standalone check (no references to unrelated projects or origins).
5. Link and metadata validation: `python3 scripts/validate_blog.py`.

## DEV.to cross-post checklist

- Set `canonical_url` to the repository article URL.
- Use the four `devto_tags` from frontmatter.
- Verify Markdown rendering, code block languages, and SVG/image URLs.
- Include series navigation and link to the study guide.
- Publish only after validation and review pass.
