# Publisher review

Maintained by the `publisher-research` skill (`.claude/skills/publisher-research/SKILL.md`).
Research and recommendations only. Nothing in this document has been submitted, posted or published.

## Summary

- **Last reviewed:** 2026-12-31
- **Positioning:** An in-memory EF Core provider that is as fast as the InMemory provider, enforces the
  relational rules of a real database, and needs no Docker.
- **Top three actions:**
  1. Fix the package listing: add a `PackageIcon` and decide on a semantic version scheme (see Packaging).
  2. Submit a listing to the awesome-dotnet list under Testing, once the user approves the pull request.
  3. Write one short article for .NET developers on "testing EF Core without the InMemory provider".
     Publish it only after the user approves the venue.

## Positioning

The claim the library can make, and the repository evidence behind it:

| Claim | Evidence in the repository |
|-------|----------------------------|
| Enforces foreign keys, unique and check constraints, NOT NULL and real transactions | `README.md`, "Why use this provider instead of the EF Core InMemory provider?"; `docs/DATABASE-FEATURES.md` |
| Passing tests fail the same way in production, for the chosen dialect | `README.md`, "Compatibility" (24 dialects listed) |
| The InMemory provider does not enforce these rules | `docs/PROVIDER-COMPARISON.md`, scenarios 1 to 14; test `InMemoryOutcomes_AreRecorded` |
| No Docker or external server needed | `README.md`, "How it works": data lives in process memory |
| Its only runtime dependency is EF Core's relational layer | `README.md`, intro; `src/.../*.csproj` |

The strongest argument is the external one. Microsoft advises against the InMemory provider for testing,
and says it does not behave like a real database. (Sources 1, 2, 3 below.) The gap this library fills is
the choice between fast-but-unfaithful (InMemory) and faithful-but-slow-or-heavy (Testcontainers, a real
server). SQLite in-memory sits between them, but its results differ from SQL Server and other engines
(Sources 1, 5).

## Repository facts

| Fact | Where | Note for discovery |
|------|-------|--------------------|
| Package id `TNagy.EntityFrameworkCore.RelationalInMemory`, MIT | `src/.../*.csproj` | Clear. The id is long, so search terms in the description and tags matter. |
| Tags: `entityframeworkcore; efcore; in-memory; relational; testing; foreign-key; transactions` | `src/.../*.csproj` | Good coverage of search terms. Add `sqlite`, `sql-server` or `testcontainers` only if they describe the library. |
| `PackageReadmeFile` set to `README.md` | `src/.../*.csproj` | Present. |
| **No `PackageIcon`** | `src/.../*.csproj` | Missing. Search results and the NuGet page show a generic icon. |
| **Version `0.0.0.<build number>`** | `src/.../*.csproj` | Reads as a pre-release or throwaway build to NuGet readers. A real semantic version looks more maintained. |
| Publishing on each successful push to `main`, via NuGet trusted publishing | `.github/workflows/publish.yml` | Shows active maintenance, once the version scheme is fixed. |
| Recent commits: CI and GitHub Actions updates, SQLite compatibility work, bulk operations | `git log` | Shows the project is actively maintained. |
| `artifacts/` holds a `1.0.0` package | `artifacts/` | An older `1.0.0` build exists. Decide whether 1.0.0 is the first public version. |

## Channels

| # | Channel | Finding | Status | Next action |
|---|---------|---------|--------|-------------|
| 1 | Microsoft testing guidance | Microsoft's "choosing a testing strategy" page compares InMemory, SQLite and Testcontainers and says InMemory is the least faithful. No listing for third-party test providers was found. | verified (Sources 1, 2) | Contact Microsoft's docs team through the EF Core docs repository (dotnet/EntityFramework.Docs) only if the user wants this. The process for it was not verified. |
| 2 | EF Core database providers page | The page lists providers with their maintainers and EF Core versions, including community providers. This library is a test provider, not a database provider, so it may not fit the page. | verified that the page exists (Source 9); fit is an open question | Decide with the user whether a test provider belongs there. |
| 3 | awesome-dotnet | The main list has a Testing category and lists Entity Framework under frameworks or ORM. It asks contributors to read its contribution guidelines first. The guidelines were not retrieved. | partly verified (Source 8) | Read the list's CONTRIBUTING file, then propose a pull request under Testing. Needs user approval. |
| 4 | .NET Foundation newsletter | Accepts news about Foundation projects, and anyone in the community may submit news about the Foundation. This library is not known to be a Foundation project. | partly verified (Source 7) | Open question: is the library a Foundation project? If not, submit through the community route only with user approval. |
| 5 | Other .NET newsletters (Dew Drop, .NET Weekly, C# Corner) | Submission and self-promotion rules were not found. | not verified | Check each newsletter's own site before submitting anything. |
| 6 | Reddit (r/dotnet, r/EntityFrameworkCore) | The rules and any weekly self-promotion thread were not found. A sibling subreddit, r/csharp, has a monthly side-project thread, which is not r/dotnet. | not verified | Read the sidebar rules first. Post only with user approval. |
| 7 | Testcontainers | Testcontainers is the high-fidelity alternative. Community modules are listed on testcontainers.com, and the community module registry is a separate repository. A module for this library is not a good fit: it is not a server. A cross-reference in the README, saying when to use Testcontainers instead, is more useful. | verified (Sources 10, 11, 14) | Add a short "when to use Testcontainers instead" paragraph to the README. Needs user approval. |
| 8 | NuGet discoverability | Microsoft recommends a README, a 128x128 PNG icon, `PackageIcon` instead of `IconUrl`, and tags that cover search terms. The guidance does not show a direct effect on downloads. | verified guidance (Sources 12, 13) | Add `PackageIcon` and fix the version scheme. See Packaging. |
| 9 | Stack Overflow and dev.to | Answering existing EF Core testing questions and linking to the library where it fits is common practice. No source was checked for this review. | not verified | Search for EF Core InMemory questions and draft answers for user review. |
| 10 | Talks and conferences | Not researched in this review. | not verified | Run the review again with the conference search added. |

## Recommended introductions

Ranked by expected reach for the effort. Each proposed action needs the user's approval before it happens.

1. **Awesome-dotnet listing (Testing).** Audience: .NET developers searching for testing libraries. Message:
   "An in-memory EF Core provider that enforces foreign keys, constraints and transactions, with no Docker."
   Action: a pull request to the list, after reading its contribution guidelines.
2. **An article for .NET developers: "Why your EF Core InMemory tests pass and production fails".** Audience:
   developers who already test with the InMemory provider. Message: show one scenario from
   `docs/PROVIDER-COMPARISON.md` (for example, a duplicate key or an orphan row) that passes on InMemory and fails
   here and in production. Action: draft the article in the repository, then publish it on the user's chosen blog.
3. **Comparison table in the README, linked from the top.** Audience: developers choosing a test strategy.
   Message: the three options (InMemory, SQLite, Testcontainers, this library) with what each enforces and
   what each costs. Action: move the comparison from `docs/PROVIDER-COMPARISON.md` into the README's first screen.
   This needs no approval beyond a normal change to the repository.

## Packaging and listing fixes

These are small changes to the project file. Each one is a change to the repository, so it needs the user's
approval before it is made.

- Add `<PackageIcon>` and an icon file (128x128 PNG, transparent). Microsoft recommends this over `IconUrl`.
- Decide on the version scheme. The current `0.0.0.<build number>` reads as a pre-release. Options: a
  semantic version set by the user, or `1.0.<build number>` if the project is ready for 1.0. The `1.0.0`
  package in `artifacts/` suggests 1.0.0 was packed before.
- Keep the description and tags aligned with the README wording, so search and the README tell the same story.

## Open questions

1. Is the library a .NET Foundation project? This decides whether the Foundation newsletter applies (channel 4).
2. Which version should the public release carry? See Packaging.
3. Should the library be listed on Microsoft's database providers page (channel 2), or does a test provider
   not fit there?
4. Which venue should the article in recommendation 2 use: the user's own blog, dev.to, or a company blog?
5. Is the user willing to post to r/dotnet and r/EntityFrameworkCore once the rules are confirmed?

## Sources

1. [Choosing a testing strategy (Microsoft Learn)](https://learn.microsoft.com/ef/core/testing/choosing-a-testing-strategy)
2. [EF Core In-Memory Database Provider (Microsoft Learn)](https://learn.microsoft.com/ef/core/providers/in-memory)
3. [Testing without the database (Microsoft Learn)](https://learn.microsoft.com/ef/core/testing/testing-without-the-database)
4. [dotnet/efcore issue 10613 on in-memory foreign key semantics](https://github.com/dotnet/efcore/issues/10613)
5. [No More SQLite: How to Write Tests With EF Core Using Testcontainers (JetBrains)](https://www.jetbrains.com/guide/dotnet/links/no-more-sqlite-how-to-write-tests-with-ef-core-using-testcontainers/)
6. [In-Memory vs. Testcontainers (nhonvo, 2025-09-07)](https://nhonvo.github.io/posts/2025-09-07-in-memory-vs-testcontainers)
7. [.NET Foundation newsletter](https://dotnetfoundation.org/news-events/newsletter)
8. [quozd/awesome-dotnet](https://github.com/quozd/awesome-dotnet)
9. [Database Providers (Microsoft Learn)](https://learn.microsoft.com/ef/core/providers)
10. [Testcontainers modules](https://testcontainers.com/modules)
11. [Testcontainers for .NET modules](https://dotnet.testcontainers.org/modules)
12. [Package authoring best practices (Microsoft Learn)](https://learn.microsoft.com/nuget/create-packages/package-authoring-best-practices)
13. [Write a high-quality README for NuGet packages (Microsoft DevBlogs)](https://devblogs.microsoft.com/nuget/?p=2703)
14. [How to Create a Testcontainers for .NET Module for Wider Ecosystem (Docker blog)](https://www.docker.com/blog/how-to-create-a-testcontainers-for-net-module-for-wider-ecosystem/)

## Change log

- 2026-12-31: First review. Covered Microsoft testing guidance, competing approaches, newsletters, awesome-dotnet,
  Reddit rules (not found), Testcontainers, NuGet listing, and EF Core providers. Introduced the packaging gaps.
- 2026-12-31: Added `PackageIcon` (`icon.png`, 128x128) to the package; verified in the packed nupkg. The
  version scheme is still open. Introductory article drafted at `docs/ARTICLE-introducing-relationalinmemory.md`.
