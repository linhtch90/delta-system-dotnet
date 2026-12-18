---
name: delta-blog-authoring
description: Write, review, and validate Delta System blog articles following the editorial roadmap, templates, evidence protocol, and docs CI checks.
---

# Writing a Delta System Blog Article

1. Read `docs/blog-series/00-editorial-roadmap.md`, `style-guide.md`, and the relevant series
   README.
2. Confirm the article is not duplicating a concept with a canonical owner; link to the
   canonical article instead.
3. Copy `docs/blog-series/_templates/article.md` into the series directory as
   `part-NN-kebab-title.md`.
4. Fill frontmatter: unique `(series, part)`, level, status, `last_verified`, `dotnet_sdk`,
   `canonical_for`, prerequisites, real `code_refs`, `tests`, `evidence_commands`, and four
   lowercase `devto_tags`.
5. Write the article using the required structure: problem, TL;DR, diagram, mental model,
   walkthrough, trade-offs, failure modes, “Prove it” evidence, design questions,
   navigation.
6. Verify commands and tests against the current code. For performance claims, create an
   evidence record under `docs/blog-series/evidence/`.
7. Update series README status and roadmap if publication status changes.
8. Run:

```bash
python3 scripts/validate_blog.py
dotnet build Delta.slnx -c Release --no-restore
dotnet test Delta.slnx -c Release --no-build
```

9. Review against the style-guide quality gates before marking `status: published`.
