# clc-logging repository instructions

## Scope and implementation

Read the request, linked issues, approved decisions, relevant [README](README.md)
sections, source and tests. Identify required changes, behavior to preserve and
outcomes to prevent. For substantive work, map each requirement to evidence in
the working notes or report. Resolve conflicts that affect the result. Use local
conventions for routine decisions and preserve unrelated work.

Choose the simplest complete implementation. Keep related decisions and cleanup
with the owner of the resource. Fix shared causes across equivalent paths and
check callers that already work. Remove superseded state, wrappers and validation
when replacing a design. Avoid speculative compatibility layers and unrelated cleanup.
If two successive fixes uncover more blockers in one area, reassess ownership and
explain the recurring cause before patching again.

Follow nearby C# and PowerShell style. Use braces even for single statements.
Keep straightforward calls compact. Preserve nullable and analyzer checks.
Keep routine tasks lightweight. Use additional tools only where they help.

## Branches and delivery

- Start new implementation work from current `origin/master` unless directed
  otherwise. Use `codex/i<number>-<description>` for issues or `codex/<description>`
  otherwise. Continue follow-ups on the existing PR branch without renaming it.
- For related issues, identify shared behavior and dependencies. Work sequentially
  in one checkout and PR unless requested otherwise. Check each issue as you go,
  then review the full diff once and verify the combined result after corrections.
- For implementation work, make logical commits, push and open or update the PR.
  Leave it unmerged. Merging, creating release tags, publishing packages and
  changing consumer repositories each require explicit authorization.

## Library and consumer contracts

- Keep Clc.Logging a setup library for Microsoft `ILogger` and native NLog.
  Preserve public signatures, named and optional arguments, overload resolution,
  configuration keys, defaults and extension points unless the change is approved.
  For breaking changes, document migration steps and exercise affected callers.
  Check dependency behavior against the locked versions. Justify new dependencies.
- Clc.Configuration supplies application identity for parameterless registration.
  Preserve explicit path and name overloads. Check rejected registration for
  unintended callbacks and mutations to services, providers or filters.
- Keep NLog factories instance-local. Preserve application providers, Microsoft
  filter precedence and reload, native layouts, routing and callback timing.
  Applications own sanitization. Use synthetic data in examples, fixtures and
  diagnostics. Keep real logs, patron data, secrets and local settings out of Git.
- Trace caller-owned and host-owned instances through bootstrap, registration,
  host construction, stop, disposal and failure. Check what a captured logger can
  still write at each transition. Preserve original failures during cleanup.
  Keep fatal logging and ordinary provider filtering distinct.
- For conventional file output, ownership depends on a held OS lock. A leftover
  lock file proves nothing about ownership. Check contention, rollover, release
  and reacquisition across processes. Verify stderr fallback and recovery without
  replay. For retention or reset changes, inspect the actual files kept and removed,
  including open files, date boundaries and unrelated files.

## Regression evidence and release safety

Use the [local verification instructions](README.md#local-verification) and
[SDK settings](global.json). Select checks by impact and preserve required CI.
For documentation alone, verify links and claims against the applicable revision.

- For defects, capture a failing example before production edits where practical.
  Use MSTest at public entry points. Cover equivalent paths, a passing control,
  failure and recovery. Check intermediate states and prohibited outcomes such
  as duplicate events, unexpected writes or lost files. Use deterministic
  synchronization and isolated temporary directories. Keep expectations independent
  of production logic. Never relax assertions or timeouts to hide a failure.
- For library changes, run locked restore, Release build and solution tests.
  Use the existing test process for writer handoff. Check actual file and stderr
  output. Report which tests ran, failed or were skipped.
- For package or consumer impact, pack and run `scripts/Test-Package.ps1`.
  Keep Worker and Web samples outside the solution and consuming the built package.
  Verify the Worker runs on the base .NET runtime alone. For version, dependency
  or release changes, check `scripts/Test-ReleaseVersions.ps1` and the relevant
  script tests in the [workflow](.github/workflows/build-test-publish.yaml).
- Preserve [tag-derived versions and publication checks](README.md#release-workflow),
  Windows and Linux CI, verification of the exact package and tag revalidation
  before NuGet login. Keep generated packages, logs and test output untracked.
  Inspect staged and unstaged changes before committing. Update the README,
  examples and tests together when the public contract changes.

## PR closure audits

A PR number suffices for a closure audit or merge-readiness review. Apply this
procedure on follow-ups too. Keep audits read-only unless explicitly authorized.
Preserve the checkout, isolate probes and leave GitHub feedback and PR state untouched.

1. Fetch the published head and current target. Record their SHAs, merge base and
   tested revision. Read the PR, issues, decisions, discussion and previous findings.
2. Reassess every approved criterion and every file in the complete diff. Trace
   shared callers, failure paths and interactions between corrections. Check fixture
   fidelity and lost assertions. Compare material findings with the base.
3. Reuse evidence while its inputs and assumptions hold. Rerun affected checks
   and obtain missing required evidence. Separate new results, inspected prior
   results, skips and unavailable checks. Recheck both remote tips before reporting.
4. Report one verdict with the candidate, criteria, evidence and limitations.

| Assessment | Ratings |
| --- | --- |
| Functional approval | GRANTED / WITHHELD |
| .NET tests | PASS / FAIL / NOT REQUIRED / UNVERIFIED |
| Package and consumer checks | PASS / FAIL / NOT REQUIRED / UNVERIFIED |
| Hosted Windows CI | PASS / FAIL / UNVERIFIED |
| Hosted Linux CI | PASS / FAIL / UNVERIFIED |
| Merge readiness | READY / NOT READY |

Withhold approval for substantive contract failures, material new or worsened
regressions or gaps in functional evidence. Report baseline defects, accepted
limitations and suggestions separately. Escalate serious data loss, privacy or
release risks. Use NOT REQUIRED only for inapplicable checks. Declare READY and
stop when approval is granted and all required checks pass.

For each substantive finding, give the location, expected and actual behavior,
evidence, baseline, impact, cause and smallest credible correction. If fixes are
needed, provide one consolidated follow-up task in a fenced `text` block with
regression checks and instructions to update the same PR and leave it unmerged.
