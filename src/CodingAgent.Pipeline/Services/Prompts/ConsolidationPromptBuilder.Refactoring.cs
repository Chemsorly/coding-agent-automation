using System.Text;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services.Prompts;

/// <summary>
/// Phased refactoring detection prompt builders.
/// Splits the monolithic refactoring prompt into focused phases:
/// Phase 0 (context extraction), Phase 1 (4 parallel sub-agents),
/// Phase 2 (aggregation), and strengthened adversarial review.
/// </summary>
public static partial class ConsolidationPromptBuilder
{
    private const string JsonCodeFence = "```json";

    // ─────────────────────────────────────────────────────────────────────
    //  Shared preamble injected at the TOP of every sub-agent prompt.
    //  Exploits primacy bias (arXiv:2307.03172 "lost in the middle").
    // ─────────────────────────────────────────────────────────────────────

    private const string RefactoringSubAgentPreamble =
$"""
## CRITICAL RULES — Read First

1. **Evidence over speculation.** Every finding must cite a specific file path + line number or code snippet. "This looks complex" is not a finding.
2. **Use the available tools.** Phase 0 listed them under `availableTools` in `{AgentWorkspacePaths.RefactoringConventionsFilePath}` and saved the output of the project's analyzers in `{AgentWorkspacePaths.RefactoringToolOutputDirectory}/`. Tool output is higher-confidence evidence than your own code reading. Query the listed MCP tools for data about the code you examine. Do NOT run builds or other commands that write build output: the other detection agents work in this workspace at the same time. Read-only analyzers that do not build are fine, and you are allowed to install them.
3. **Declare what you did NOT check.** List files/areas you skipped due to context limits in the `notChecked` field of your output.
4. **Reasoning length scales with severity.** 1-2 sentences for low-impact observations. 4-6 sentences with full evidence chain for high-impact findings.
5. **Do NOT modify source code.** Only produce the findings output file.
6. **Out of scope:** `{AgentWorkspacePaths.MetadataDirectory}/`, `{AgentWorkspacePaths.BrainDirectory}/`, `.git/`, generated code, and files ignored by git. These are pipeline scratch space or tooling, not project code. Never report findings in them.
7. **Tag evidence honestly.** Each `evidenceSources` entry names how you got the evidence:
   - `tool:<tool>:<rule-id>` — output of a compiler, linter, analyzer or MCP tool that actually ran (by you or Phase 0). Nothing else is `tool:`.
   - `grep:<pattern>` — a text search, with the pattern you searched for.
   - `usage-search:<symbol>` — a reference search, with the result (e.g. `usage-search:FooService.Bar:0-callers`).
   - `code-reading:<file>:L<line>` — your own reading of the code.
   - `hotspot:<file>` — change frequency. This says how often a file changes, not that anything is wrong with it.

""";

    // ─────────────────────────────────────────────────────────────────────
    //  Phase 0: Context Extraction
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Phase 0 prompt: extracts project conventions, layer rules, and intentional
    /// design choices. Output grounds subsequent phases — prevents flagging
    /// idiomatic patterns as smells (SmellBench: 63% of detected smells were false positives).
    /// </summary>
    /// <param name="includeCoverage">
    /// When <c>true</c> (default), includes the test-coverage step. Pass <c>false</c> for focused
    /// scans whose focus is neither <see cref="RefactoringScanFocus.All"/> nor <see cref="RefactoringScanFocus.Tests"/>
    /// — the coverage step is the slowest part of Phase 0 and only Agent D reads it.
    /// </param>
    public static string BuildRefactoringContextExtractionPrompt(bool includeCoverage = true)
    {
        var sb = new StringBuilder();

        sb.AppendLine("# Phase 0: Project Context Extraction");
        sb.AppendLine();
        sb.AppendLine("You are extracting the project's own conventions and design philosophy.");
        sb.AppendLine("This context will be given to downstream analysis agents to prevent false positives.");
        sb.AppendLine("Your goal: define what THIS project considers correct, not what textbooks say.");
        sb.AppendLine();

        PromptBuilder.AppendSection(sb, "## What to Read", s =>
        {
            s.AppendLine("1. **README.md** and any top-level documentation");
            s.AppendLine("2. **Architecture docs** in `docs/`, and the brain skills in your steering (when present)");
            s.AppendLine("3. **Solution structure** — list all projects, identify layers and their intended relationships");
            s.AppendLine("4. **Key configuration files** — `.editorconfig`, `Directory.Build.props`, `package.json`, `pyproject.toml`, linter configs");
            s.AppendLine("5. **A sample of 5-10 representative source files** — identify the project's actual style");
            s.AppendLine("6. **Test project structure** — understand the testing philosophy");
        });

        PromptBuilder.AppendSection(sb, "## Evidence Sources", s =>
        {
            s.AppendLine("The detection agents run after you, at the same time, in this workspace. Prepare the tool evidence");
            s.AppendLine("they will use, so they do not each run builds:");
            s.AppendLine();
            s.AppendLine("1. **MCP tools.** Check your available MCP tools for additional data sources — for example code quality or");
            s.AppendLine("   static analysis services, issue trackers, error tracking or observability. Note the ones that hold data");
            s.AppendLine("   about this repository and what each reports.");
            s.AppendLine("2. **The project's own analyzers.** Find the build, lint and analysis commands the project uses (CI workflows,");
            s.AppendLine("   build scripts, README). Run the ones that report warnings without changing tracked files, once, and save");
            s.AppendLine($"   each raw output to `{AgentWorkspacePaths.RefactoringToolOutputDirectory}/<name>.txt`. You may install tools.");
            if (includeCoverage)
            {
                s.AppendLine("3. **Test coverage.** If the project has tests, run them once with code coverage and save the coverage report");
                s.AppendLine($"   (Cobertura XML, lcov or a JSON summary) to `{AgentWorkspacePaths.RefactoringToolOutputDirectory}/coverage.<ext>`. Use the project's own");
                s.AppendLine("   coverage setup when it has one (for example coverlet in the test projects, jacoco, pytest-cov, c8 or nyc).");
                s.AppendLine("   Otherwise you may install a coverage tool outside the repository (for example `dotnet-coverage` or `coverage`),");
                s.AppendLine("   but do not change tracked files. Stop the test run after 20 minutes (for example `timeout 20m <command>`).");
                s.AppendLine("   Failing tests are fine as long as a report was written. Name this entry `coverage` under `availableTools`; if");
                s.AppendLine("   no report was written, say why in its `reports` field.");
                s.AppendLine("4. List all of them under `availableTools` below. If a source fails or needs credentials you do not have, skip it");
                s.AppendLine("   and say why in its `reports` field.");
            }
            else
            {
                s.AppendLine("3. List all of them under `availableTools` below. If a source fails or needs credentials you do not have, skip it");
                s.AppendLine("   and say why in its `reports` field.");
            }
        });

        PromptBuilder.AppendSection(sb, "## What to Extract", s =>
        {
            s.AppendLine($"Produce a JSON file at `{AgentWorkspacePaths.RefactoringConventionsFilePath}` with this structure:");
            s.AppendLine();
            s.AppendLine(JsonCodeFence);
            s.AppendLine("{");
            s.AppendLine("  \"techStack\": \"e.g., .NET 9, ASP.NET Core, Blazor Server, EF Core\",");
            s.AppendLine("  \"projectStructure\": [");
            s.AppendLine("    { \"name\": \"ProjectName\", \"layer\": \"domain|application|infrastructure|presentation\", \"purpose\": \"brief\" }");
            s.AppendLine("  ],");
            s.AppendLine("  \"namingConventions\": {");
            s.AppendLine("    \"classes\": \"e.g., PascalCase, suffix Services with 'Service'\",");
            s.AppendLine("    \"interfaces\": \"e.g., prefix with I\",");
            s.AppendLine("    \"files\": \"e.g., one class per file, match class name\"");
            s.AppendLine("  },");
            s.AppendLine("  \"intentionalPatterns\": [");
            s.AppendLine("    \"Description of patterns that look unusual but are intentional — do NOT flag these\"");
            s.AppendLine("  ],");
            s.AppendLine("  \"abstractionPhilosophy\": \"e.g., 'minimal interfaces, prefer concrete unless tested in isolation'\",");
            s.AppendLine("  \"testingPhilosophy\": \"e.g., 'unit tests for logic, E2E for integration, no mocks for simple classes'\",");
            s.AppendLine("  \"knownDebt\": [");
            s.AppendLine("    \"Acknowledged technical debt the team is aware of — do NOT re-flag\"");
            s.AppendLine("  ],");
            s.AppendLine("  \"layerRules\": [");
            s.AppendLine("    \"e.g., 'Infrastructure must not reference Presentation'\",");
            s.AppendLine("    \"e.g., 'Agent projects communicate only through interfaces in Pipeline'\"");
            s.AppendLine("  ],");
            s.AppendLine("  \"availableTools\": [");
            s.AppendLine($"    {{ \"name\": \"e.g., build-warnings\", \"kind\": \"command|mcp\", \"how\": \"the command, or the MCP server and tool\", \"output\": \"{AgentWorkspacePaths.RefactoringToolOutputDirectory}/build-warnings.txt, or null for MCP tools\", \"reports\": \"what it reports, or why it was skipped\" }}");
            s.AppendLine("  ]");
            s.AppendLine("}");
            s.AppendLine("```");
        });

        PromptBuilder.AppendSection(sb, "## Rules", s =>
        {
            s.AppendLine("- **Observe, don't judge.** This phase extracts what IS, not what should be.");
            s.AppendLine("- **intentionalPatterns is critical.** If a pattern looks unusual but is clearly deliberate");
            s.AppendLine("  (used consistently, matches docs/comments, has tests), list it here.");
            s.AppendLine("- **knownDebt** lists debt the team acknowledged in documentation, decision records, the brain skills in your steering, or the issue tracker.");
            s.AppendLine("  Do NOT copy inline TODO/FIXME/HACK comments into knownDebt — a later agent checks each of those against the current code.");
            s.AppendLine($"- Describe the project code only. Do NOT describe `{AgentWorkspacePaths.MetadataDirectory}/` or `{AgentWorkspacePaths.BrainDirectory}/` — they are pipeline scratch space, not project code.");
            s.AppendLine("- Use the brain skills in your steering (when present) — they contain curated lessons.");
            s.AppendLine("- Keep the output concise. Each field should be 1-3 sentences, not paragraphs.");
        });

        return sb.ToString();
    }

    // ─────────────────────────────────────────────────────────────────────
    //  Phase 1, Agent A: Structural Debt
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Agent A prompt: focused on duplicated logic, structural drift, complexity,
    /// and over-engineering. Receives hotspot data and Phase 0 conventions.
    /// </summary>
    public static string BuildRefactoringStructuralDebtPrompt()
    {
        return BuildSubAgentScaffold(
            agentTitle: "Agent A: Structural Debt Detection",
            focusKeyword: "structural debt",
            focusDescription: "patterns where incremental changes have created global incoherence.",
            appendExtraIntro: null,
            appendCategories: s =>
            {
                s.AppendLine("1. **Duplicated logic** — Similar code patterns repeated across multiple files that could be extracted.");
                s.AppendLine("   Look for: near-identical method bodies, copy-pasted error handling, repeated validation logic,");
                s.AppendLine("   similar DTO transformations in multiple locations.");
                s.AppendLine();
                s.AppendLine("2. **Structural drift** — Areas where the architecture has diverged from the intended design.");
                s.AppendLine("   Consult `.agent/refactoring-conventions.json` for layer rules. Look for: imports crossing");
                s.AppendLine("   layer boundaries, services doing work outside their responsibility, components that grew");
                s.AppendLine("   beyond their original scope.");
                s.AppendLine();
                s.AppendLine("3. **Overly complex areas** — Methods or classes that have grown too large or have too many responsibilities.");
                s.AppendLine("   Metrics: methods >50 lines, classes >500 lines, constructors with >6 parameters,");
                s.AppendLine("   methods with >4 levels of nesting. Focus on hotspot files — complexity in rarely-touched code");
                s.AppendLine("   is low priority.");
                s.AppendLine();
                s.AppendLine("4. **Over-engineering & unnecessary abstraction** — Wrapper classes that pass through without logic;");
                s.AppendLine("   factory/builder patterns where a constructor would suffice; configuration options nobody uses.");
                s.AppendLine("   **This category has the highest false-positive rate in published benchmarks.** An interface with one");
                s.AppendLine("   production implementation is NOT a finding when it is registered for dependency injection, has test");
                s.AppendLine("   doubles (mocks or fakes in test projects), or is the seam across a project boundary.");
                s.AppendLine("   **Check `.agent/refactoring-conventions.json` → `intentionalPatterns` before flagging.**");
                s.AppendLine("   If the project's philosophy is \"minimal interfaces\", a missing interface is NOT a finding.");
            },
            explorationSectionTitle: "## Exploration Strategy",
            appendExploration: s =>
            {
                s.AppendLine($"1. Read `{AgentWorkspacePaths.HotspotAnalysisFilePath}` — start with the top 15 most-changed files");
                s.AppendLine("2. Read `.agent/refactoring-conventions.json` — understand what's intentional vs accidental");
                s.AppendLine("3. For each hotspot file: read it, assess structural health against the 4 categories above");
                s.AppendLine("4. Then read 5 files NOT in the hotspot list (stable but potentially problematic)");
                s.AppendLine("5. For duplication detection: when you find a pattern in one file, grep for similar patterns elsewhere");
            },
            spec: new FindingsOutputSpec
            {
                OutputPath = AgentWorkspacePaths.RefactoringStructuralFindingsFilePath,
                Categories = RefactoringCategories.Structural,
                EvidenceHint = "Concrete code snippet or line reference proving the issue",
                EvidenceSourcesExample = "\"code-reading:File.cs:L42\", \"grep:catch (Exception ex)\", \"tool:dotnet-build:CA1502\"",
                CrossReferenceHint = "Second file/location that corroborates (duplication partner, drift boundary, etc.)",
                ImpactHint = "What goes wrong because of this — be specific",
                SuggestedFixHint = "Brief approach, not full implementation"
            },
            appendQualityBar: s =>
            {
                s.AppendLine("- Every finding MUST have `crossReference` — a second location proving the issue isn't isolated.");
                s.AppendLine("  For duplication: the other copy. For drift: the layer rule violated + the import. For complexity: the callers affected.");
                s.AppendLine("- For duplication, find EVERY copy, not just two: put the search that lists them in `scopeQuery`.");
                s.AppendLine("- For duplication, compare the copies with each other and list every behavioral difference in `evidence`:");
                s.AppendLine("  a guard, call, side effect, error path or order of steps that one copy has and another does not.");
                s.AppendLine("  Write \"no differences\" when the copies behave the same. A difference you do not list is lost in the shared code.");
                s.AppendLine("- Findings about over-engineering require proof the abstraction is never extended: check all implementations");
                s.AppendLine("  of the interface, check test mocks, check DI registrations, check git history for attempts to add implementations.");
                s.AppendLine("- **Do NOT flag patterns listed in `intentionalPatterns`.** If unsure, skip it.");
                s.AppendLine("- Prefer fewer high-quality findings over many shallow ones. Maximum 10 findings.");
            });
    }

    // ─────────────────────────────────────────────────────────────────────
    //  Phase 1, Agent B: Correctness & Hygiene
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Agent B prompt: focused on TODOs, dead code, obvious bugs, and stale documentation.
    /// Uses enumerate-then-verify pattern — deterministic enumeration first, then assessment.
    /// </summary>
    public static string BuildRefactoringCorrectnessPrompt()
    {
        return BuildSubAgentScaffold(
            agentTitle: "Agent B: Correctness & Hygiene Detection",
            focusKeyword: "correctness and hygiene",
            focusDescription: "concrete issues that are wrong, dead, or misleading.",
            appendExtraIntro: null,
            appendCategories: s =>
            {
                s.AppendLine("1. **TODO/HACK/FIXME comments** — Left by previous work, indicating incomplete implementation.");
                s.AppendLine("   Not all TODOs are actionable — only flag ones that indicate a real gap or risk.");
                s.AppendLine("   Some TODOs are deferred review findings (e.g. `NOTE [WARNING]`; legacy `TODO` markers also count). Treat them like any other TODO:");
                s.AppendLine("   verify the problem still exists in the current code, and drop it if the code already handles it.");
                s.AppendLine();
                s.AppendLine("2. **Dead code & unused artifacts** — Unreferenced methods, classes, interfaces, or files.");
                s.AppendLine("   Includes: unused using directives beyond IDE cleanup, orphaned files from removed features,");
                s.AppendLine("   parameters that are never used, private methods never called.");
                s.AppendLine();
                s.AppendLine("3. **Obvious bugs** — High-confidence correctness issues ONLY. You must be certain the code is wrong:");
                s.AppendLine("   null dereference after a code path that doesn't guarantee non-null, off-by-one in boundary");
                s.AppendLine("   checks, unreachable code paths (dead branches), resource leaks (opened but never disposed),");
                s.AppendLine("   logic errors where conditions are always true/false, race conditions in shared mutable state.");
                s.AppendLine("   **Do NOT flag \"potential\" issues you're unsure about.** Only high-confidence bugs.");
                s.AppendLine();
                s.AppendLine("4. **Stale documentation & misleading comments** — XML doc comments describing behavior the code");
                s.AppendLine("   no longer exhibits; README sections referencing removed features; comments explaining \"why\"");
                s.AppendLine("   that reference conditions no longer true; parameter descriptions that don't match signatures.");
            },
            explorationSectionTitle: "## Exploration Strategy: Enumerate Then Verify",
            appendExploration: s =>
            {
                s.AppendLine("Research shows LLM agents miss absences when scanning for bad patterns.");
                s.AppendLine("Flip the approach: enumerate what exists, then verify each item.");
                s.AppendLine();
                s.AppendLine("**For TODOs/HACKs/FIXMEs:**");
                s.AppendLine("1. Search the codebase: grep/search for `TODO`, `HACK`, `FIXME`, `XXX`, `WORKAROUND`, `NOTE [WARNING]`");
                s.AppendLine("2. For each result: read the surrounding context and assess if it indicates a real gap");
                s.AppendLine("3. Discard TODOs that are aspirational (\"TODO: nice to have\") — keep ones indicating broken/incomplete behavior");
                s.AppendLine();
                s.AppendLine("**For dead code:**");
                s.AppendLine($"1. Check the tool output in `{AgentWorkspacePaths.RefactoringToolOutputDirectory}/` and the MCP tools in `availableTools` for unused-code");
                s.AppendLine("   reports — the highest-confidence approach. Common sources: compiler warnings (CS0219, IDE0051),");
                s.AppendLine("   `eslint --rule no-unused-vars`, `pylint`, `deadcode`. If none covers unused code, you may install and run");
                s.AppendLine("   a read-only analyzer that does not build.");
                s.AppendLine("2. If no tools available: enumerate public types/methods in key files, then search for their usages.");
                s.AppendLine("   A public method with zero callers outside its own class is a dead code candidate.");
                s.AppendLine("3. Check git history for recently-deleted features — their support code may linger.");
                s.AppendLine();
                s.AppendLine("**For bugs:**");
                s.AppendLine("1. Focus on hotspot files (high churn = more likely to contain recent regressions)");
                s.AppendLine("2. Read error handling paths specifically — bugs hide in catch blocks and edge cases");
                s.AppendLine("3. Check null safety: follow nullable references through code paths and verify guards exist");
                s.AppendLine("4. When a bug is one instance of a pattern (the same faulty catch, guard or call in several places),");
                s.AppendLine("   search for every instance and put the search in `scopeQuery`. A fix for half the instances is not a fix.");
                s.AppendLine();
                s.AppendLine("**For stale docs:**");
                s.AppendLine("1. Read method signatures, then read their XML doc comments — do they match?");
                s.AppendLine("2. Check README.md for references to files/features that no longer exist");
                s.AppendLine("3. Check inline comments that reference specific behavior — verify the behavior still exists");
            },
            spec: new FindingsOutputSpec
            {
                OutputPath = AgentWorkspacePaths.RefactoringCorrectnessFindingsFilePath,
                Categories = RefactoringCategories.Correctness,
                EvidenceHint = "The exact code snippet or comment text proving the issue",
                EvidenceSourcesExample = "\"grep:TODO\", \"tool:dotnet-build:IDE0051\", \"usage-search:FooService.Bar:0-callers\"",
                CrossReferenceHint = "For dead code: proof of zero callers. For bugs: the code path that triggers it. For stale docs: the actual behavior vs documented behavior.",
                ImpactHint = "What goes wrong or what cognitive cost this imposes",
                SuggestedFixHint = "Brief approach"
            },
            appendQualityBar: s =>
            {
                s.AppendLine("- **Dead code findings MUST include proof of zero usage** — either tool output or a usage search showing no callers.");
                s.AppendLine("  Do NOT flag code as dead without searching for references. Reflection, DI registration, and test mocks can create invisible references.");
                s.AppendLine("- **Bug findings MUST demonstrate a concrete failure scenario** — not \"this could fail\" but \"when X is null at L42, L47 dereferences it without a guard.\"");
                s.AppendLine("- **TODO findings must include the surrounding context** — the comment alone is not enough. Show what's incomplete or broken.");
                s.AppendLine("- **Stale doc findings must show both** the documented claim AND the actual code behavior side-by-side.");
                s.AppendLine("- Findings sourced from deterministic tools (grep, linter, compiler warnings) are inherently higher quality.");
                s.AppendLine("  Tag them as described in the critical rules.");
                s.AppendLine("- Maximum 10 findings. Prefer bugs > dead code > stale docs > TODOs (by impact).");
            });
    }

    // ─────────────────────────────────────────────────────────────────────
    //  Phase 1, Agent C: Design Consistency
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Agent C prompt: focused on naming inconsistencies and primitive obsession.
    /// Heavily depends on Phase 0 conventions output to define what "consistent" means.
    /// </summary>
    public static string BuildRefactoringDesignConsistencyPrompt()
    {
        return BuildSubAgentScaffold(
            agentTitle: "Agent C: Design Consistency Detection",
            focusKeyword: "design consistency",
            focusDescription: "patterns where naming, typing, or API shape deviates from the project's own conventions.",
            appendExtraIntro: s =>
            {
                s.AppendLine("**This agent depends heavily on `.agent/refactoring-conventions.json`.** Read it first.");
                s.AppendLine("Your job is to find deviations from the project's OWN standards, not generic best practices.");
                s.AppendLine();
            },
            appendCategories: s =>
            {
                s.AppendLine("1. **Naming inconsistencies** — Classes, methods, or variables that don't follow the project's naming conventions.");
                s.AppendLine("   Use `namingConventions` from conventions.json as your reference. Examples:");
                s.AppendLine("   - Service classes without the expected suffix (e.g., `FooHandler` when convention is `FooService`)");
                s.AppendLine("   - Interfaces that don't follow the prefix/suffix pattern");
                s.AppendLine("   - Files whose names don't match their primary class");
                s.AppendLine("   - Methods using different verb patterns than the rest of the codebase (e.g., `Fetch` vs `Get` vs `Load`)");
                s.AppendLine("   - Inconsistent casing in specific contexts (event names, configuration keys, JSON properties)");
                s.AppendLine();
                s.AppendLine("2. **Primitive obsession** — Using strings, ints, or raw types to represent domain concepts.");
                s.AppendLine("   Look for:");
                s.AppendLine("   - String parameters representing structured data (emails, URLs, IDs, file paths) without validation");
                s.AppendLine("   - Magic numbers/strings without named constants — especially repeated across multiple files");
                s.AppendLine("   - Repeated validation logic for the same concept in multiple call sites");
                s.AppendLine("   - Method signatures with multiple same-typed parameters that could be confused (e.g., `void Move(string from, string to)`)");
                s.AppendLine("   - Enums that should be polymorphic types (switch statements over the same enum in many places)");
            },
            explorationSectionTitle: "## Exploration Strategy",
            appendExploration: s =>
            {
                s.AppendLine("**For naming inconsistencies:**");
                s.AppendLine("1. Read `namingConventions` from conventions.json — this IS the truth");
                s.AppendLine("2. Enumerate class/interface names across projects (list files, read declarations)");
                s.AppendLine("3. For each naming convention rule: verify compliance across a representative sample");
                s.AppendLine("4. Focus on PUBLIC API surface — internal inconsistencies matter less");
                s.AppendLine("5. Only flag patterns that appear more than once — a single oddly-named class might be intentional");
                s.AppendLine();
                s.AppendLine("**For primitive obsession:**");
                s.AppendLine("1. Look at method signatures in service interfaces — these define the API contracts");
                s.AppendLine("2. Search for repeated string-typed parameters with the same name across different methods");
                s.AppendLine("   (e.g., `string repositoryUrl` appearing in 5+ method signatures = candidate for a value type)");
                s.AppendLine("3. Search for magic strings/numbers: look for string literals and numeric constants used in");
                s.AppendLine("   conditional logic. If the same literal appears in 3+ places, it should be a constant or enum.");
                s.AppendLine("4. Check switch statements over enums — if the same enum is switched over in 4+ locations,");
                s.AppendLine("   it may be a candidate for polymorphism (but check `intentionalPatterns` first).");
            },
            spec: new FindingsOutputSpec
            {
                OutputPath = AgentWorkspacePaths.RefactoringDesignFindingsFilePath,
                Categories = RefactoringCategories.Design,
                EvidenceHint = "The specific naming deviation or primitive usage with concrete examples",
                EvidenceSourcesExample = "\"grep:string repositoryUrl\", \"usage-search:repositoryUrl:5-signatures\"",
                CrossReferenceHint = "For naming: the convention rule violated + examples of correct naming elsewhere. For primitives: multiple locations using the same raw type for the same concept.",
                ImpactHint = "Cognitive cost, confusion risk, or bug risk from the inconsistency",
                SuggestedFixHint = "Brief approach — rename to X, introduce value type Y, extract constant Z"
            },
            appendQualityBar: s =>
            {
                s.AppendLine("- **Naming findings require a convention rule reference.** \"This name seems odd\" is not a finding.");
                s.AppendLine("  \"Convention says services end with 'Service' but `FooHandler` doesn't follow this\" IS a finding.");
                s.AppendLine("- **Primitive obsession findings require 3+ occurrences.** A single string parameter is not primitive obsession.");
                s.AppendLine("  The same concept passed as raw string through 3+ call sites IS primitive obsession.");
                s.AppendLine("- Every naming and primitive-obsession finding needs a `scopeQuery` that lists all occurrences, so the fix is complete.");
                s.AppendLine("- **Do NOT flag naming in test projects** unless conventions.json explicitly covers test naming.");
                s.AppendLine("- **Do NOT flag names that match `intentionalPatterns`** from conventions.json.");
                s.AppendLine("- This agent has the highest false-positive risk. Be conservative. Maximum 8 findings.");
            });
    }

    // ─────────────────────────────────────────────────────────────────────
    //  Phase 1, Agent D: Test Gap Detection
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Agent D prompt: focused on production code that no test checks. Reads the coverage report
    /// Phase 0 saved; falls back to search proof that no test references the code.
    /// </summary>
    public static string BuildRefactoringTestGapPrompt()
    {
        var sb = new StringBuilder();

        sb.Append(RefactoringSubAgentPreamble);

        sb.AppendLine("# Agent D: Test Gap Detection");
        sb.AppendLine();
        sb.AppendLine("You are one of several parallel analysis agents. Your focus is **test gaps** —");
        sb.AppendLine("production code whose behavior no test checks, so a regression in it would go unnoticed.");
        sb.AppendLine();

        PromptBuilder.AppendSection(sb, "## Your Category", s =>
        {
            s.AppendLine("1. **Test gaps** — Production code with branching logic, error handling or a public contract that no test exercises.");
            s.AppendLine("   Look for: public methods with conditions or loops and no test that calls them, catch blocks and error paths");
            s.AppendLine("   no test reaches, parsing and validation code tested only on the happy path.");
            s.AppendLine("   **Not a finding:** generated code, plain data types (records, DTOs, enums), constants, simple properties,");
            s.AppendLine("   dependency-injection registration, and code that `testingPhilosophy` in `.agent/refactoring-conventions.json`");
            s.AppendLine("   says is tested another way (for example only end-to-end).");
        });

        PromptBuilder.AppendSection(sb, "## Exploration Strategy", s =>
        {
            s.AppendLine($"1. Read `{AgentWorkspacePaths.RefactoringConventionsFilePath}` — `testingPhilosophy` and `availableTools`.");
            s.AppendLine("2. If `availableTools` has a `coverage` entry with an output file, read that report. It is your primary evidence:");
            s.AppendLine("   it lists the lines and branches no test executed.");
            s.AppendLine($"3. Read `{AgentWorkspacePaths.HotspotAnalysisFilePath}` — start with the top 15 most-changed files. Code that changes often and has");
            s.AppendLine("   no tests carries the highest risk.");
            s.AppendLine("4. For each candidate file: find its uncovered methods in the coverage report. Without a report, find the test files");
            s.AppendLine("   that should cover it (by the project's test naming and folder layout) and search them for the type and method names.");
            s.AppendLine("5. Read each uncovered method and decide whether it holds logic worth a test (see \"Not a finding\" above).");
        });

        AppendFindingsOutputFormat(sb, new FindingsOutputSpec
        {
            OutputPath = AgentWorkspacePaths.RefactoringTestGapFindingsFilePath,
            Categories = RefactoringCategories.TestGaps,
            EvidenceHint = "The uncovered lines from the coverage report, or the search showing that no test references the code",
            EvidenceSourcesExample = "\"tool:coverage:src/Foo.cs:L40-L58\", \"grep:FooService -- tests\"",
            CrossReferenceHint = "The test file that should cover this code, or where the tests for this area live",
            ImpactHint = "Which regression would go unnoticed — be specific",
            SuggestedFixHint = "The methods and behaviors (inputs, branches, error paths) the missing tests should cover"
        });

        PromptBuilder.AppendSection(sb, "## Quality Bar", s =>
        {
            s.AppendLine("- **Every finding MUST prove the gap** — either a `tool:coverage:<file>:L<start>-L<end>` source naming the uncovered");
            s.AppendLine("  lines from the coverage report, or a `grep:` source showing that no test file references the method or type.");
            s.AppendLine("- Name the methods and the behaviors the missing tests should cover in `suggestedFix`.");
            s.AppendLine("- One finding per production file: group the gaps of one file into one finding.");
            s.AppendLine("- Prefer hotspot files. A gap in code that has not changed for months is low priority.");
            s.AppendLine("- Maximum 8 findings.");
        });

        return sb.ToString();
    }

    // ─────────────────────────────────────────────────────────────────────
    //  Shared Phase 1 scaffold
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds the common scaffold for a Phase 1 sub-agent prompt. The preamble, intro header,
    /// section structure (## Your Categories, ## Exploration Strategy, ## Output Format,
    /// ## Quality Bar) and the return value are shared; only the per-agent texts and spec vary.
    /// </summary>
    /// <param name="agentTitle">The agent's title, e.g. "Agent A: Structural Debt Detection".</param>
    /// <param name="focusKeyword">The bold focus keyword in the intro, e.g. "structural debt".</param>
    /// <param name="focusDescription">The second intro line describing the focus domain.</param>
    /// <param name="appendExtraIntro">
    /// Optional extra lines appended after the standard two-line intro and before the first section.
    /// The callback is responsible for appending its own trailing blank line when needed.
    /// Pass <see langword="null"/> for agents that have no extra intro text (Agents A and B).
    /// </param>
    /// <param name="appendCategories">Action that writes the "## Your Categories" section body.</param>
    /// <param name="explorationSectionTitle">Full section heading for the exploration section; may differ per agent.</param>
    /// <param name="appendExploration">Action that writes the exploration section body.</param>
    /// <param name="spec">Per-agent findings output spec (output path, categories, evidence hints).</param>
    /// <param name="appendQualityBar">Action that writes the "## Quality Bar" section body.</param>
    private static string BuildSubAgentScaffold( // NOSONAR S107 — private builder; params are independent prompt sections
        string agentTitle,
        string focusKeyword,
        string focusDescription,
        Action<StringBuilder>? appendExtraIntro,
        Action<StringBuilder> appendCategories,
        string explorationSectionTitle,
        Action<StringBuilder> appendExploration,
        FindingsOutputSpec spec,
        Action<StringBuilder> appendQualityBar)
    {
        var sb = new StringBuilder();

        sb.Append(RefactoringSubAgentPreamble);

        sb.AppendLine($"# {agentTitle}");
        sb.AppendLine();
        sb.AppendLine($"You are one of several parallel analysis agents. Your focus is **{focusKeyword}** —");
        sb.AppendLine(focusDescription);
        sb.AppendLine();

        appendExtraIntro?.Invoke(sb);

        PromptBuilder.AppendSection(sb, "## Your Categories", appendCategories);
        PromptBuilder.AppendSection(sb, explorationSectionTitle, appendExploration);
        AppendFindingsOutputFormat(sb, spec);
        PromptBuilder.AppendSection(sb, "## Quality Bar", appendQualityBar);

        return sb.ToString();
    }

    /// <summary>
    /// The per-agent texts of the findings output format written by <see cref="AppendFindingsOutputFormat"/>.
    /// </summary>
    private sealed record FindingsOutputSpec
    {
        public required string OutputPath { get; init; }
        public required IReadOnlyList<string> Categories { get; init; }
        public required string EvidenceHint { get; init; }
        public required string EvidenceSourcesExample { get; init; }
        public required string CrossReferenceHint { get; init; }
        public required string ImpactHint { get; init; }
        public required string SuggestedFixHint { get; init; }
    }

    /// <summary>
    /// Appends the findings output format shared by the three Phase 1 agents: a JSON object with the
    /// findings and the areas the agent did not check.
    /// </summary>
    private static void AppendFindingsOutputFormat(StringBuilder sb, FindingsOutputSpec spec)
    {
        PromptBuilder.AppendOutputFormatHeading(sb);
        sb.AppendLine();
        sb.AppendLine($"Write findings to `{spec.OutputPath}` as a JSON object:");
        sb.AppendLine();
        sb.AppendLine(JsonCodeFence);
        sb.AppendLine("{");
        sb.AppendLine("  \"findings\": [");
        sb.AppendLine("    {");
        sb.AppendLine("      \"title\": \"Short descriptive title\",");
        sb.AppendLine($"      \"category\": \"{RefactoringCategories.ToSchemaList(spec.Categories)}\",");
        sb.AppendLine("      \"affectedFiles\": [\"src/path/to/File.cs\"],");
        sb.AppendLine($"      \"evidence\": \"{spec.EvidenceHint}\",");
        sb.AppendLine($"      \"evidenceSources\": [{spec.EvidenceSourcesExample}],");
        sb.AppendLine($"      \"crossReference\": \"{spec.CrossReferenceHint}\",");
        sb.AppendLine("      \"scopeQuery\": \"When the finding is one instance of a repeated pattern: the search that lists every instance, e.g. git grep -n 'pattern' -- src\",");
        sb.AppendLine($"      \"impact\": \"{spec.ImpactHint}\",");
        sb.AppendLine($"      \"suggestedFix\": \"{spec.SuggestedFixHint}\"");
        sb.AppendLine("    }");
        sb.AppendLine("  ],");
        sb.AppendLine("  \"notChecked\": [\"Files or areas you skipped, and why\"]");
        sb.AppendLine("}");
        sb.AppendLine("```");
        sb.AppendLine();
    }

    // ─────────────────────────────────────────────────────────────────────
    //  Phase 2a: Per-Agent Scoring
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Phase 2a prompt: one per detection agent. Each instance reads its own findings file,
    /// applies the convention filter and evidence quality gate from the combined Phase 2,
    /// scores surviving findings on the three axes, and writes a compact candidates file.
    /// </summary>
    /// <param name="focus">
    /// Which detection agent to score. Must be <see cref="RefactoringScanFocus.Structure"/>,
    /// <see cref="RefactoringScanFocus.Correctness"/>, <see cref="RefactoringScanFocus.Design"/>,
    /// or <see cref="RefactoringScanFocus.Tests"/>.
    /// <see cref="RefactoringScanFocus.All"/> is not valid — each Phase 2a instance handles exactly one agent.
    /// </param>
    public static string BuildRefactoringPhase2aPrompt(RefactoringScanFocus focus)
    {
        var (findingsFile, outputFile, agentLabel) = focus switch
        {
            RefactoringScanFocus.Structure => (AgentWorkspacePaths.RefactoringStructuralFindingsFilePath, AgentWorkspacePaths.RefactoringPhase2aStructuralFilePath, "Agent A: structural debt"),
            RefactoringScanFocus.Correctness => (AgentWorkspacePaths.RefactoringCorrectnessFindingsFilePath, AgentWorkspacePaths.RefactoringPhase2aCorrectnessFilePath, "Agent B: correctness & hygiene"),
            RefactoringScanFocus.Design => (AgentWorkspacePaths.RefactoringDesignFindingsFilePath, AgentWorkspacePaths.RefactoringPhase2aDesignFilePath, "Agent C: design consistency"),
            RefactoringScanFocus.Tests => (AgentWorkspacePaths.RefactoringTestGapFindingsFilePath, AgentWorkspacePaths.RefactoringPhase2aTestGapsFilePath, "Agent D: test gaps"),
            _ => throw new ArgumentOutOfRangeException(nameof(focus), focus, "Phase 2a requires a specific focus (Structure, Correctness, Design, or Tests)")
        };

        var categories = RefactoringCategories.ForFocus(focus);
        var categoryList = string.Join(", ", categories.Select(c => $"`{c}`"));

        var sb = new StringBuilder();

        sb.AppendLine($"# Phase 2a scoring for {focus}");
        sb.AppendLine();
        sb.AppendLine($"You are the Phase 2a scoring agent for {agentLabel}. Your job: apply the quality gate,");
        sb.AppendLine("filter against project conventions, score surviving findings, and write a compact candidates file.");
        sb.AppendLine("The final aggregator (Phase 2b) will combine your output with the other agents' outputs.");
        sb.AppendLine("Do NOT add new findings; only evaluate what the detection agent produced.");
        sb.AppendLine();

        sb.AppendLine("## Inputs");
        sb.AppendLine();
        sb.AppendLine("Read ALL of the following files:");
        sb.AppendLine($"1. `{findingsFile}` — {agentLabel} findings");
        sb.AppendLine($"2. `{AgentWorkspacePaths.RefactoringConventionsFilePath}` — Phase 0: project conventions");
        sb.AppendLine($"3. `{AgentWorkspacePaths.HotspotAnalysisFilePath}` — Git hotspot data");
        sb.AppendLine();
        sb.AppendLine($"The findings file holds a `findings` array and a `notChecked` list. Categories in scope: {categoryList}.");
        sb.AppendLine("If the findings file is missing or is not valid JSON, write an empty array `[]` to the output file and stop.");
        sb.AppendLine();

        sb.AppendLine("## Step 1: Filter Against Conventions");
        sb.AppendLine();
        sb.AppendLine($"For each finding in `{findingsFile}`, check against `{AgentWorkspacePaths.RefactoringConventionsFilePath}`:");
        sb.AppendLine("- Does it flag something listed in `intentionalPatterns`? → **DROP IT**");
        sb.AppendLine($"- Does it flag something listed in `knownDebt`? → **DROP IT** (team already knows). This does not apply to `{RefactoringCategories.Todo}` findings: they come from inline comments, which knownDebt does not cover.");
        sb.AppendLine("- Does it contradict `abstractionPhilosophy`? (e.g., flagging missing interface when philosophy says \"minimal interfaces\") → **DROP IT**");
        sb.AppendLine("- Does it contradict `testingPhilosophy`? → **DROP IT**");
        sb.AppendLine($"- Does it target `{AgentWorkspacePaths.MetadataDirectory}/`, `{AgentWorkspacePaths.BrainDirectory}/`, generated code, or files ignored by git? → **DROP IT**");
        sb.AppendLine();

        sb.AppendLine("## Step 2: Evidence Quality Gate");
        sb.AppendLine();
        sb.AppendLine("Reject findings whose evidence does not meet the bar for their category:");
        sb.AppendLine($"- `{RefactoringCategories.Bug}`: `evidence` MUST show a concrete failure scenario — the input or state, the line that goes wrong, and the wrong outcome. Otherwise DROP.");
        sb.AppendLine($"- `{RefactoringCategories.DeadCode}`: MUST have a `usage-search:` or `tool:` source showing zero references. Otherwise DROP.");
        sb.AppendLine($"- `{RefactoringCategories.Duplication}`: `crossReference` MUST name the other copy. Otherwise DROP.");
        sb.AppendLine($"- `{RefactoringCategories.NamingInconsistency}`: MUST cite the convention rule it violates. Otherwise DROP.");
        sb.AppendLine($"- `{RefactoringCategories.PrimitiveObsession}`: MUST show 3+ occurrences with a `grep:` or `usage-search:` source. Otherwise DROP.");
        sb.AppendLine($"- `{RefactoringCategories.TestGap}`: MUST have a `tool:coverage:` source naming the uncovered lines, or a `grep:` source showing that no test file references the code. Otherwise DROP.");
        sb.AppendLine($"- `{RefactoringCategories.StructuralDrift}`, `{RefactoringCategories.Complexity}`, `{RefactoringCategories.OverEngineering}`, `{RefactoringCategories.Todo}`, `{RefactoringCategories.StaleDocumentation}`:");
        sb.AppendLine("  may use \"code-reading:\" alone but receive a capped evidence score of 1 unless a `tool:`, `grep:` or `usage-search:` source corroborates them.");
        sb.AppendLine("- `hotspot:` is a priority signal, not evidence. It never satisfies this gate and never raises the evidence score.");
        sb.AppendLine("- A `tool:` source counts only when it names a compiler, linter, analyzer or MCP tool and its rule or query. A search or a file read tagged `tool:` counts as `grep:` or `code-reading:`.");
        sb.AppendLine();

        sb.AppendLine("## Step 3: Score Surviving Findings");
        sb.AppendLine();
        sb.AppendLine($"Bugs (category `{RefactoringCategories.Bug}`) are not scored on these axes — they always rank above other findings.");
        sb.AppendLine($"Set `is_bug = true` and use the evidence quality (1-3) as `evidence_score` for ordering bugs.");
        sb.AppendLine();
        sb.AppendLine("Score every non-bug surviving finding on three axes (each 1-3):");
        sb.AppendLine();
        sb.AppendLine("| Axis | 3 (high) | 2 (medium) | 1 (low) |");
        sb.AppendLine("|------|----------|------------|---------|");
        sb.AppendLine($"| **Hotspot frequency** | File in top 10 hotspots | File in top 11-20 | Not in hotspot list |");
        sb.AppendLine($"| **Evidence strength** | Tool-confirmed or multi-source | Code reading with crossReference | Single observation |");
        sb.AppendLine($"| **Scope feasibility** | <10 files affected | 10-20 files | 20-30 files |");
        sb.AppendLine();
        sb.AppendLine("Final score = hotspot_score × evidence_score × scope_score.");
        sb.AppendLine();

        sb.AppendLine("## Output Format");
        sb.AppendLine();
        sb.AppendLine($"Write compact candidates to `{outputFile}` as a JSON array:");
        sb.AppendLine();
        sb.AppendLine(JsonCodeFence);
        sb.AppendLine("[");
        sb.AppendLine("  {");
        sb.AppendLine("    \"title\": \"Short descriptive title\",");
        sb.AppendLine($"    \"category\": \"{RefactoringCategories.ToSchemaList(categories)}\",");
        sb.AppendLine("    \"is_bug\": false,");
        sb.AppendLine("    \"total_score\": 9,");
        sb.AppendLine("    \"hotspot_score\": 3,");
        sb.AppendLine("    \"evidence_score\": 3,");
        sb.AppendLine("    \"scope_score\": 3,");
        sb.AppendLine("    \"primary_file\": \"src/path/File.cs\",");
        sb.AppendLine("    \"rationale\": \"One sentence: what goes wrong and why it matters\",");
        sb.AppendLine("    \"finding\": { }");
        sb.AppendLine("  }");
        sb.AppendLine("]");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Field notes:");
        sb.AppendLine("- `primary_file`: the first entry of the finding's `affectedFiles`.");
        sb.AppendLine("- `finding`: the full original finding object verbatim from the findings file — do not modify it.");
        sb.AppendLine("- `total_score`: for bugs, set to 0 (ordering by `evidence_score`); for others, hotspot × evidence × scope.");
        sb.AppendLine("- Write an empty array `[]` when all findings are dropped.");
        sb.AppendLine("- A missing output file means this sub-agent failed.");

        return sb.ToString();
    }

    // ─────────────────────────────────────────────────────────────────────
    //  Phase 2b: Final Aggregation & Prioritization
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Phase 2b prompt: aggregates the pre-scored compact candidates from the Phase 2a
    /// per-agent scoring agents, deduplicates cross-file, ranks, and produces final proposals.
    /// Convention filtering and evidence quality gating are already done by Phase 2a.
    /// </summary>
    /// <param name="maxProposals">Maximum number of proposals to select.</param>
    /// <param name="issueContext">Open issues context to avoid duplicating.</param>
    /// <param name="outcomeContext">Past implemented/rejected proposals for feedback.</param>
    /// <param name="focus">Which detection agent ran. <see cref="RefactoringScanFocus.All"/> (default) lists all four candidates files and produces the same output as before this parameter existed.</param>
    public static string BuildRefactoringAggregationPrompt(
        int maxProposals = 3,
        string? issueContext = null,
        string? outcomeContext = null,
        RefactoringScanFocus focus = RefactoringScanFocus.All)
    {
        var sb = new StringBuilder();

        sb.AppendLine("# Phase 2b: Aggregation & Prioritization");
        sb.AppendLine();
        sb.AppendLine("You are the final aggregator combining pre-scored candidates from the Phase 2a per-agent scoring agents");
        sb.AppendLine("into final, actionable refactoring proposals. Convention filtering and evidence quality gating are already");
        sb.AppendLine("done — your job is cross-file deduplication, ranking, and converting to the final proposal format.");
        sb.AppendLine("Do NOT add new findings; only curate what the Phase 2a agents produced.");
        sb.AppendLine();

        sb.AppendLine("## Inputs");
        sb.AppendLine();
        sb.AppendLine("Read ALL of the following files:");

        // List only the Phase 2a candidates files of the agents that ran, numbered from 1.
        var inputNumber = 1;
        if (focus is RefactoringScanFocus.All or RefactoringScanFocus.Structure)
            sb.AppendLine($"{inputNumber++}. `{AgentWorkspacePaths.RefactoringPhase2aStructuralFilePath}` — Phase 2a candidates: structural debt");
        if (focus is RefactoringScanFocus.All or RefactoringScanFocus.Correctness)
            sb.AppendLine($"{inputNumber++}. `{AgentWorkspacePaths.RefactoringPhase2aCorrectnessFilePath}` — Phase 2a candidates: correctness & hygiene");
        if (focus is RefactoringScanFocus.All or RefactoringScanFocus.Design)
            sb.AppendLine($"{inputNumber++}. `{AgentWorkspacePaths.RefactoringPhase2aDesignFilePath}` — Phase 2a candidates: design consistency");
        if (focus is RefactoringScanFocus.All or RefactoringScanFocus.Tests)
            sb.AppendLine($"{inputNumber}. `{AgentWorkspacePaths.RefactoringPhase2aTestGapsFilePath}` — Phase 2a candidates: test gaps");

        sb.AppendLine();
        sb.AppendLine("Each candidates file is a JSON array of pre-scored candidate objects (or an empty array when Phase 2a dropped all findings).");
        sb.AppendLine("If a candidates file is missing or is not valid JSON, that Phase 2a agent failed. Continue with the other files");
        sb.AppendLine("and record the failure in the analysis log.");
        sb.AppendLine();

        if (focus != RefactoringScanFocus.All)
        {
            var categories = RefactoringCategories.ForFocus(focus);
            var categoryList = string.Join(", ", categories.Select(c => $"`{c}`"));
            sb.AppendLine($"This scan is focused on {focus}: only the agent listed above ran. Propose only findings in these categories: {categoryList}.");
            sb.AppendLine();
        }

        sb.AppendLine("## Aggregation Steps");
        sb.AppendLine();
        sb.AppendLine("### Step 1: Deduplicate");
        sb.AppendLine();
        sb.AppendLine("Multiple Phase 2a agents may have candidates for the same file or overlapping concerns:");
        sb.AppendLine("- If two candidates reference the same `primary_file` with related issues → merge into one candidate");
        sb.AppendLine("- If a structural candidate and a correctness candidate describe the same root cause → keep the one with the higher `total_score`");
        sb.AppendLine("- Preserve the best `evidence`, `crossReference` and `scopeQuery` from both when merging (from the `finding` field)");
        sb.AppendLine();
        sb.AppendLine("### Step 2: Rank by Score");
        sb.AppendLine();
        sb.AppendLine("Rank all surviving candidates in this order:");
        sb.AppendLine("1. **Bugs first.** All candidates with `is_bug = true` rank above all non-bugs. Order bugs by `evidence_score` descending.");
        sb.AppendLine("2. **Non-bugs by total_score.** Order all non-bug candidates by `total_score` descending.");
        sb.AppendLine();
        sb.AppendLine("3. **Spread the work.** Select at most one proposal per `primary_file`.");
        sb.AppendLine("   Skip a candidate whose `primary_file` is the main subject of an open issue listed below — that file already has work queued.");
        sb.AppendLine();
        sb.AppendLine("### Step 3: Format as Proposals");
        sb.AppendLine();
        sb.AppendLine($"Select the top **{maxProposals}** candidates by rank and convert them into the final proposal format.");
        sb.AppendLine();

        // Insert issue context (open issues to avoid duplicating)
        if (!string.IsNullOrEmpty(issueContext))
        {
            sb.Append(issueContext);
            sb.AppendLine();
        }

        // Insert outcome context (past implemented/rejected)
        if (!string.IsNullOrEmpty(outcomeContext))
        {
            sb.Append(outcomeContext);
            sb.AppendLine();
        }

        PromptBuilder.AppendOutputFormatHeading(sb);
        sb.AppendLine();
        sb.AppendLine($"Produce the final proposals at `{AgentWorkspacePaths.RefactoringProposalsFilePath}` as a JSON array:");
        sb.AppendLine();
        sb.AppendLine(JsonCodeFence);
        sb.AppendLine("[");
        sb.AppendLine("  {");
        sb.AppendLine("    \"title\": \"Short descriptive title of the refactoring opportunity\",");
        sb.AppendLine($"    \"category\": \"{RefactoringCategories.ToSchemaList(RefactoringCategories.ForFocus(focus))}\",");
        sb.AppendLine("    \"affectedFiles\": [\"src/path/to/File1.cs\", \"src/path/to/File2.cs\"],");
        sb.AppendLine("    \"rationale\": \"The problem: what goes wrong or what it costs, and why it matters\",");
        sb.AppendLine("    \"description\": \"The change: what to change, as one concrete approach\",");
        sb.AppendLine("    \"evidence\": \"File.cs:L42-L47\\n<the decisive code or tool output, quoted verbatim>\",");
        sb.AppendLine("    \"evidenceSources\": [\"tool:dotnet-build:IDE0051\", \"usage-search:Foo.Bar:0-callers\", \"code-reading:File.cs:L42\"],");
        sb.AppendLine("    \"scopeQuery\": \"git grep -n 'pattern' -- src\",");
        sb.AppendLine("    \"prerequisites\": [\"Add characterization tests for X before refactoring\"],");
        sb.AppendLine("    \"estimatedEffort\": \"small|medium|large\",");
        sb.AppendLine("    \"riskLevel\": \"low|medium|high\",");
        sb.AppendLine("    \"technique\": \"Extract Method|Inline Class|Rename|Introduce Value Type|etc.\",");
        sb.AppendLine("    \"acceptanceCriteria\": [");
        sb.AppendLine("      \"Zero references to old name OldService remain in .cs files\",");
        sb.AppendLine("      \"Extracted class registered in DI container\"");
        sb.AppendLine("    ]");
        sb.AppendLine("  }");
        sb.AppendLine("]");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Always write this file. If the steps above drop every finding, write an empty array: `[]`.");
        sb.AppendLine("A missing file fails the scan.");
        sb.AppendLine();
        sb.AppendLine("### Field Definitions");
        sb.AppendLine();
        sb.AppendLine("- **category** (required) — the category of the finding the proposal comes from, exactly as listed in the schema above.");
        sb.AppendLine("- **rationale** (required) — the problem. State what goes wrong, or what it costs, and commit to it: \"X causes Y because Z.\"");
        sb.AppendLine($"  For `{RefactoringCategories.Bug}`, state the failure scenario: the input or state, and the wrong outcome.");
        sb.AppendLine("- **description** (required) — the change. Propose ONE approach; do not offer alternatives (\"X or Y\").");
        sb.AppendLine("  For `duplication`, list each behavioral difference between the copies and say whether the shared code keeps it");
        sb.AppendLine("  (for example as a parameter) or removes it, and why removing it is safe. Write \"The copies behave the same\" when they do.");
        sb.AppendLine("- **evidence** (required) — the decisive code or tool output, quoted verbatim, starting with the file and line range.");
        sb.AppendLine("  Copy it from the sub-agent finding; do not paraphrase.");
        sb.AppendLine("- **evidenceSources** (required) — list of evidence that supports this proposal. Prefix with type:");
        sb.AppendLine("  `tool:` (linter/compiler output), `code-reading:` (manual inspection), `grep:` (pattern search),");
        sb.AppendLine("  `usage-search:` (reference count), `hotspot:` (git frequency). Multi-source proposals are higher quality.");
        sb.AppendLine("- **scopeQuery** — the search that lists every instance this proposal must change. Required when the finding is one");
        sb.AppendLine($"  instance of a repeated pattern (always for `{RefactoringCategories.Duplication}`, `{RefactoringCategories.NamingInconsistency}`, `{RefactoringCategories.PrimitiveObsession}`).");
        sb.AppendLine("  Every match is in scope unless `description` excludes it by name. Run it before you finish: every file it");
        sb.AppendLine("  matches must be in `affectedFiles` or excluded in `description`.");
        sb.AppendLine("- **prerequisites** — prep work needed. If affected files lack test coverage, MUST include");
        sb.AppendLine("  \"Add characterization tests for X before refactoring\". Do NOT reference other proposals by number");
        sb.AppendLine("  (e.g., \"proposal #1\") — GitHub will autolink #N to wrong issues.");
        sb.AppendLine("- **estimatedEffort** — `small` (<5 files), `medium` (5-15 files), `large` (15-30 files).");
        sb.AppendLine("- **riskLevel** — `low` (rename/move), `medium` (extract/restructure), `high` (interface changes).");
        sb.AppendLine("- **technique** — named refactoring pattern if applicable.");
        sb.AppendLine("- **acceptanceCriteria** (required, 2-4 items) — Verifiable conditions proving the refactoring was correctly applied.");
        sb.AppendLine("  A separate review agent validates each criterion against the PR diff. Criteria drive automatic fix iterations");
        sb.AppendLine("  when violated — write them to catch what a careless implementation would miss.");
        sb.AppendLine();
        sb.AppendLine("  Rules:");
        sb.AppendLine("  - Describe WHAT must be true after, not HOW to do it. Good: \"No remaining callers of X\". Bad: \"Create file Y.cs\"");
        sb.AppendLine("  - Must be verifiable from the git diff or test results alone. No runtime, no benchmarks, no subjective quality.");
        sb.AppendLine("  - Do NOT repeat pipeline invariants (\"build passes\", \"tests pass\") — those are enforced separately.");
        sb.AppendLine("  - Each criterion must test a DISTINCT concern. No rephrased duplicates.");
        sb.AppendLine("  - Prefer negative assertions (\"no references remain\", \"no callers exist\") — they catch incomplete implementations.");
        sb.AppendLine("  - When `scopeQuery` is set, one criterion MUST state that no match of the pattern remains (apart from the exclusions in `description`).");
        sb.AppendLine($"  - For `{RefactoringCategories.Bug}`, one criterion MUST require a test that reproduces the failure scenario and passes after the fix.");
        sb.AppendLine($"  - For `{RefactoringCategories.TestGap}`, the criteria MUST name the behaviors the new tests cover, and one criterion MUST state that no production (non-test) file changes.");
        sb.AppendLine($"  - For `{RefactoringCategories.Duplication}` with behavioral differences, one criterion MUST state that each listed difference is kept or removed as `description` says.");
        sb.AppendLine("  - Do NOT use #N notation — GitHub autolinks to wrong issues.");
        sb.AppendLine();
        sb.AppendLine("  Examples by category:");
        sb.AppendLine("  - dead-code: \"No remaining callers or references to deleted methods in .cs files\"");
        sb.AppendLine("  - rename: \"Zero occurrences of old name in source, test, and configuration files\"");
        sb.AppendLine("  - extract-class: \"Original class no longer contains the extracted methods\", \"New class is registered in DI\"");
        sb.AppendLine("  - duplication: \"Duplicated logic consolidated to single call site\", \"The guard only the retry copy had is kept on the retry path\"");
        sb.AppendLine("  - bug: \"A test that sets X to null before calling Y fails before the fix and passes after it\"");
        sb.AppendLine("  - test-gap: \"Tests cover the null-input and timeout paths of FooService.Parse\", \"No production (non-test) file changes\"");
        sb.AppendLine();
        sb.AppendLine("## Writing for the Implementer");
        sb.AppendLine();
        sb.AppendLine("Each proposal becomes an issue for an engineer who has not seen this analysis:");
        sb.AppendLine("- Do NOT mention the analysis agents (A, B, C), phases, scores, rankings, or this scan in any text field.");
        sb.AppendLine("- Keep the issue self-contained: name the files, symbols and line ranges the engineer needs.");
        sb.AppendLine("- Keep it short. A shorter, well-scoped issue is more likely to be implemented correctly.");
        sb.AppendLine("- Every number you state (occurrences, lines, files, counts) must come from a command you ran on this commit. Give the command in `scopeQuery` or `evidence`.");
        sb.AppendLine($"- {PromptBuilder.IssueBodyDependencyExampleRule}");
        sb.AppendLine();
        sb.AppendLine("## Scope Constraints");
        sb.AppendLine();
        sb.AppendLine("Each proposal MUST be achievable by a single agent in one run:");
        sb.AppendLine("- Maximum ~30 affected files (source + test) per proposal");
        sb.AppendLine("- If a finding would touch more files, drop it and record it in the analysis log as scope-exceeded");
        sb.AppendLine("- Prefer mechanical, low-risk changes over sweeping architectural ones");
        sb.AppendLine("- Do NOT propose changes spanning serialization boundaries simultaneously");
        sb.AppendLine("- One concern per proposal: do not bundle two classes' decompositions into one proposal");
        sb.AppendLine();
        sb.AppendLine("## Also Produce");
        sb.AppendLine();
        sb.AppendLine($"Write a brief analysis log at `{AgentWorkspacePaths.RefactoringAnalysisFilePath}` containing:");
        sb.AppendLine("- Total candidates received from Phase 2a agents (structural, correctness, design, test-gaps), and any Phase 2a agent whose file was missing or invalid");
        sb.AppendLine("- How many were dropped (duplicates, scope-exceeded)");
        sb.AppendLine("- The ranking scores for the top candidates");
        sb.AppendLine("- Which candidates were dropped and why (one line each)");

        return sb.ToString();
    }
}
