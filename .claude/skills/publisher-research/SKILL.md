---
name: publisher-research
description: Research where and how TNagy.EntityFrameworkCore.RelationalInMemory should be introduced to gain users, and update the publisher-review document (docs/PUBLISHER-REVIEW.md) with dated, sourced findings. Use when the user asks for publisher research, promotion or distribution ideas, how to make the library more popular, or to refresh the publisher review.
---

# Publisher research

Goal: keep `docs/PUBLISHER-REVIEW.md` current with research on where and how this library can be
introduced so that more developers find and adopt it. The document is the only deliverable. This skill
never posts, submits, publishes, opens pull requests or contacts anyone. Those actions need the user's
explicit go-ahead, and the review lists them as proposed next steps.

## 1. Read the current state

- Read `docs/PUBLISHER-REVIEW.md`. If it does not exist, create it from the section layout in step 5.
- Keep the existing change log, sources and decisions. Earlier findings move to the history section
  when they are superseded. Do not delete them silently.

## 2. Collect facts from the repository

Read these. Do not invent numbers; quote what the files say.

- `README.md`: the pitch, the "Why use this provider instead of the EF Core InMemory provider?" section,
  the dialect count and the compatibility table.
- `src/TNagy.EntityFrameworkCore.RelationalInMemory/*.csproj`: package id, description, tags, license,
  `PackageReadmeFile`, `PackageIcon`, version scheme and target framework.
- `.github/workflows/publish.yml` and `ci.yml`: how and when packages are published.
- `docs/DATABASE-FEATURES.md` and `docs/PROVIDER-COMPARISON.md`: the evidence for comparisons with
  EF Core InMemory.
- `git log --oneline -20`: recent activity, which shows the project is maintained.

Record the facts that matter for discoverability. Examples: a missing package icon, a version scheme
(`0.0.0.<build number>`) that looks like a pre-release to NuGet readers, and whether the comparison with
the InMemory provider is backed by a test.

## 3. Research channels with WebSearch

Send the searches in one turn, in `standard` mode. Use `extended` only for a channel that comes back thin
or outdated. Cover at least these channels:

1. **Testing-strategy positioning.** Microsoft's guidance on EF Core testing and on the InMemory provider.
   The angle: this is the "fast like InMemory, faithful like a real database, no Docker" option.
2. **Competing approaches.** SQLite in-memory, Testcontainers and the InMemory provider. Note what each
   does better or worse, and where this library fits.
3. **Newsletters and community news.** .NET newsletters and their submission rules.
4. **Curated lists.** awesome-dotnet and similar lists, and their contribution rules.
5. **Forums and social.** r/dotnet, r/EntityFrameworkCore, Stack Overflow, Hacker News and dev.to. Check the
   subreddit rules before recommending a post.
6. **EF Core ecosystem listings.** Microsoft's database providers page and how third-party providers get listed.
7. **Testcontainers and community modules.** Whether a module or a cross-link makes sense.
8. **NuGet discoverability.** README, icon, tags and versioning guidance.
9. **Talks and conferences.** Call-for-proposals pages for .NET events.

For each channel record: the finding, the source as a markdown link, whether the rule or claim is
verified, and the next action. If a search gives no usable answer, write "not verified" and do not guess.

## 4. Judge and rank

For each channel, rate it on:

- **Reach**: how many .NET developers who test with EF Core read it.
- **Fit**: whether the library's real strength is what the channel's audience needs.
- **Cost**: effort, and whether it needs a public post, which needs user approval.

Keep the top three recommendations separate and explain them in one sentence each.

## 5. Update `docs/PUBLISHER-REVIEW.md`

Use these sections, in this order:

1. **Summary**: the last-reviewed date (today's date), the positioning in one sentence, and the top three actions.
2. **Positioning**: the claim the library can make, backed by a repository fact.
3. **Repository facts**: the facts from step 2, each with its file reference.
4. **Channels**: a table of channel, finding, status (`verified`, `not verified`, `needs decision`), next action.
5. **Recommended introductions**: ranked, each with the audience, the message and the proposed action.
6. **Packaging and listing fixes**: small changes that improve discovery, such as an icon or a semver version.
7. **Open questions**: decisions for the user.
8. **Sources**: a numbered list of the links used.
9. **Change log**: one line per review, with the date and what changed.

Write the document in plain English. Keep claims short and sourced. Do not add the user's personal details
or email to the document.

## 6. Report

Show the user the summary, the top three actions and the open questions, directly in the reply. Name the
file as a link: [PUBLISHER-REVIEW.md](docs/PUBLISHER-REVIEW.md). Say which channels were not verified.
Ask before any external action, such as a newsletter submission, a pull request to a list or a post.
