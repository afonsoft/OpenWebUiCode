namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Command pack embutido de engenharia
/// (SPEC-20261218-command-pack-engineering): templates versionados no
/// servidor que reutilizam o pipeline de repo commands. Eles são defaults de
/// baixa precedência — project/global com o mesmo nome substituem o builtin.
/// Nenhum template usa shell expansion nem contém credenciais.
/// </summary>
internal static class EngineeringCommandPack
{
    private const string Verify = """
        Verify the requested target: $ARGUMENTS

        If the target is empty, infer it from the current workspace diff or most recent change.

        1. Inspect the relevant diff, docs, tests, and project scripts before choosing commands.
        2. Run the narrowest meaningful validation first; expand only when the evidence requires it.
        3. Do not modify production code unless the user explicitly asked for a fix. If validation fails because of the current change, report the evidence and propose the minimal fix.
        4. Finish with exact commands run, pass/fail results, relevant errors, coverage or browser evidence when applicable, and what was not verified.
        """;

    private const string Review = """
        Review the current workspace diff or this target: $ARGUMENTS

        Do not modify files. First read any applicable REVIEW.md or repository review guidance. Inspect the diff and surrounding code, then verify each candidate finding against the actual code before reporting it.

        Report only concrete findings, ordered by severity, with file:line, evidence, impact, and a minimal suggested fix. Distinguish pre-existing issues from regressions. If there are no findings, say so and list any important residual risk or coverage gap.
        """;

    private const string SecurityReview = """
        Perform a security review of the current workspace diff or this target: $ARGUMENTS

        Do not modify files. Focus on authentication/authorization, injection, secret exposure, cryptography, deserialization, dependency or workflow changes, trust boundaries, logging/privacy, and unsafe handling of untrusted repository or MCP content.

        Verify exploitability before reporting. Report only concrete, actionable findings ordered by severity, with file:line, attack scenario, evidence, and minimal mitigation. If there are no findings, state that clearly and list residual risks or areas not reviewed.
        """;

    private const string DeepResearch = """
        Research this question deeply: $ARGUMENTS

        Use web_search and fetch_url for current primary or official sources whenever possible. Cross-check important claims across independent sources, note dates/version sensitivity, and separate verified facts from inference.

        Produce a concise report with direct URL citations, key findings, conflicting evidence, implications for this project, and unresolved questions. Do not invent citations, copy large passages, or save artifacts unless the user asks.
        """;

    private const string Doctor = """
        Diagnose the agent and workspace setup for this target: $ARGUMENTS

        If the target is empty, inspect the current project/workspace. Review project instructions, build/test commands, CI hints, repo binding, hooks, permissions, sandbox/config signals, and obvious missing or contradictory setup. Prefer read-only inspection; ask before any command that mutates state.

        Report findings ordered by severity with exact evidence and a concrete fix for each. Separate what is healthy from what is broken or unknown. Do not change files, settings, hooks, or permissions.
        """;

    private const string Init = """
        Initialize or improve concise agent instructions for this repository: $ARGUMENTS

        Inspect the codebase, README, build/test scripts, CI configuration, and any existing AGENTS.md, CLAUDE.md, rules, or harness documentation. Keep root instructions short and put detail in referenced docs or path-scoped rules only when useful. If no project or repository is bound or detected, ask the user to bind or select a repository instead of writing instructions into a scratch workspace.

        Never overwrite existing instructions blindly. If content already exists, first show a concise proposed diff and ask for confirmation before writing. For a new project, create a practical initial AGENTS.md with architecture, commands, validation, hard rules, and agent workflow. Validate referenced paths/commands after writing.
        """;

    /// <summary>Entries embutidos, em ordem estável de exibição.</summary>
    internal static IReadOnlyList<RepoEntry> Entries { get; } =
    [
        new RepoEntry("verify", "chat.cmd_pack_verify",
            "builtin:commands/verify.md", Verify, Scope: "builtin", Mode: "build"),
        new RepoEntry("review", "chat.cmd_pack_review",
            "builtin:commands/review.md", Review, Scope: "builtin", Mode: "plan"),
        new RepoEntry("security-review", "chat.cmd_pack_security_review",
            "builtin:commands/security-review.md", SecurityReview,
            Scope: "builtin", Mode: "plan"),
        new RepoEntry("deep-research", "chat.cmd_pack_deep_research",
            "builtin:commands/deep-research.md", DeepResearch,
            Scope: "builtin", Mode: "plan"),
        new RepoEntry("doctor", "chat.cmd_pack_doctor",
            "builtin:commands/doctor.md", Doctor, Scope: "builtin", Mode: "plan"),
        new RepoEntry("init", "chat.cmd_pack_init",
            "builtin:commands/init.md", Init, Scope: "builtin", Mode: "build"),
    ];

    /// <summary>
    /// Mescla commands descobertos com defaults embutidos. Entries descobertas
    /// permanecem primeiro e vencem por nome; builtins só preenchem lacunas.
    /// </summary>
    internal static IReadOnlyList<RepoEntry> MergeWithDefaults(IReadOnlyList<RepoEntry> discovered)
    {
        var merged = new List<RepoEntry>(discovered);
        var names = discovered.Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        merged.AddRange(Entries.Where(e => names.Add(e.Name)));
        return merged;
    }
}
