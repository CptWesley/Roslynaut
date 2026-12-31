# Changelog

Every release of the [Roslynaut](https://www.nuget.org/packages/Roslynaut/) package, newest first. The entry of the latest version is also its `PackageReleaseNotes` in `src/Roslynaut/Roslynaut.csproj`, which nuget.org shows.

## 0.5.1 (unreleased)

- change_context tells why code changed, from outside the code: the pull requests of a commit, of the commits that last changed a symbol, line or file, or of the current branch, with the issues or work items behind them, their parents, descriptions and discussions. It reads them from GitHub, GitHub Enterprise Server, GitLab, Gitea, Forgejo or Azure DevOps, whichever the git remote is on.
- work_items searches and lists the issues or work items there, such as the open ones; work_item and pull_request return one with its discussions and what it is linked to.
- These tools use the credentials git has for the host, never prompt for any, and keep them in memory only. They recognize self-hosted platforms by asking the host, or by the git setting roslynaut.<url>.platform: see the README.
- symbol_source with history gives the full hashes of the commits, which every platform's API takes. It gave abbreviated ones, which some refuse, such as Azure DevOps'.
- symbol_source with history follows the right lines in a file with edits that are not committed yet. It took the lines of the edited file for those of the last commit, so it gave the history of other lines, or none.
- Every tool states all four MCP annotations: readOnlyHint, destructiveHint, idempotentHint and openWorldHint. Most left some out, which clients read as destructive and open to the network, as for run_tests, which had none. Some were wrong: debug_inspect said it was read-only, but its expressions can call methods of the program; process_dump said it was not destructive, but it overwrites the file at path; insert_before_symbol and insert_after_symbol said they were destructive, but they only add code.

## 0.5.0 (2026-12-16)

- Loading a solution builds a project once more, on its own, when its design-time build throws while the projects build in parallel, as Buildalyzer now and then does. The whole load failed, and the tool call with it.
- A tool that fails with an AggregateException holding one exception, as parallel code throws, reports that exception's type and message. It reported "AggregateException: One or more errors occurred." with the cause in parentheses.
- diagnostics gives the location of the diagnostics that analyzers report in files that are not C# code, such as additional files, a .globalconfig or the project file: the file, line, column and the line's text. It gave them none, and reported those with the same message as one, such as a warning about four files once.
- diagnostics with the filePath of such a file, such as a .globalconfig, returns the diagnostics in it. It ignored the path and returned those of the whole solution.
- fix_all, code_actions and apply_code_action fix the diagnostics in such files with the fixes of the project's analyzer packages, such as DotNetProjectFile.Analyzers' for a trailing comma in a .globalconfig, also when the fix has no fix-all of its own, and write the files. fix_all said there were no such diagnostics to fix, and code_actions took C# files only.
- The tools that take a C# file say so when given an additional file or a global config. They ignored the path, or failed with a NullReferenceException.
- Symbol paths name the types and members of the assemblies a project references, such as packages and the framework, where nothing in the solution's source has the path: fully qualified (System.Collections.Generic.List<T>.Add), partly (Generic.List<T>) or by the type's name alone (JsonConvert.SerializeObject). So symbol_source gives a package type's source from its PDB by name, and definition, references and the other tools that take a symbol path find them too. They found only the solution's own declarations, and suggested only those.
- Symbol paths take metadata names of generic types and methods, as Dictionary`2 and a documentation ID's Select``2, a generic method without its type parameters' names followed by its parameters, as Select<,>(IEnumerable<TSource>, Func<TSource, TResult>), and parameter types without nullable annotations, as Format(string, object) for Format(string, object?). They named nothing.
- A symbol path that names nothing suggests the parameters, locals and members, close in spelling, of what the path did reach, and the referenced assemblies' types where the solution's source has no name close to it. It suggested no parameters or locals, and nothing from referenced assemblies.
- symbol_il disassembles the types and members of referenced assemblies, such as a package's or the framework's, from the assembly that has their code, past reference assemblies and type forwarders. It said they had no IL.
- throws on a member of a referenced assembly gives the exceptions its documentation lists, without a site. It returned none.
- The tools that need a symbol's declaration say that a referenced assembly's symbol is declared there, not in the solution's source, and that symbol_source, decompile and symbol_il read its code: replace_symbol_body, insert_before_symbol and insert_after_symbol, which said it had 0 declarations, and callees, which returned nothing; and safe_delete_symbol, rename_symbol, change_signature, extract_interface, move_to_namespace and control_flow, which said only that it was not declared in source. unused_symbols and code_metrics refuse a scope of such a type, or of a variable of one, of which they listed the members, and search_pattern and find_operations one of such a symbol, in which they searched nothing.
- symbol_asm compiles the types and members of referenced assemblies too, such as a package's or the framework's, from the assembly with their code; the type arguments of such generic code bind in a file of a project that references it. It refused them.
- type_layout lays out the classes and structs of referenced assemblies too, in a project that references them, so type arguments can be the solution's types. It said they were not declared in the solution.
- decompile takes projectPath and a symbol path instead of an assembly and name: of a referenced assembly's symbol, decompiled from the assembly with its code, or of the solution's, compiled from current source, so lowered shows current code without a build. It took an assembly's path only, which definition gave.
- The tools that read an assembly take a NuGet package too, in any version, referenced or not: decompile, assembly_il, assembly_asm, assembly_sources and the baseline of api_diff, as Id@Version or just Id for the latest stable version, with projectPath for its package sources and target framework. They took a file's path only, so the package had to be found by hand. Their parameter assemblyPath is now called assembly.
- assembly_diff shows how a type or member differs between two versions of a NuGet package, or two builds of an assembly, as the diff of its decompiled code, with what each version depends on.
- verify_pending's diffs end with the diff. With git's core.autocrlf, as Git for Windows sets it, they ended with its warnings that LF will be replaced by CRLF.
- assembly_sources takes projectPath and the symbol path of a referenced assembly's symbol instead of an assembly and member.
- resolve_stack_trace with referenced gives the frames of referenced assemblies, such as packages and the framework, their symbol path and their line in the source their PDB lists, downloaded as for symbol_source, telling overloads apart by the frame's parameter types. Those frames had no symbol.
- workspace_symbols with includeReferenced also finds the types of referenced assemblies, after the solution's declarations.
- diagnostics compiles a project against the target framework of a referenced project that its build uses, such as netstandard2.0 of a project for net10.0 and netstandard2.0. It used the framework that project loaded for, its first, and so reported errors the build does not have, such as CS1705 on a higher version of netstandard, and missed errors in the code that uses the project. The tools that compile current source, such as symbol_il, symbol_asm, type_layout and evaluate, failed on those errors; preview_edit and the edits that check for new errors missed the same ones.
- run_tests with testOutput returns what each test wrote, passed ones too, such as a throwaway test that prints how a library behaves. It took a run of dotnet test with a detailed console logger to see it.
- run_tests lists the skipped and inconclusive tests by name with the reason, in SkippedTests. It only counted them.
- run_tests takes environment variables for the build and the tests (environment).
- run_tests with stackTraces false leaves out the failures' stack traces, for a shorter result where the messages say enough, as for snapshot mismatches.
- run_tests under Microsoft.Testing.Platform keeps what a failed test wrote out of its message and stack trace. Lines it wrote that began with "at" showed up in the stack trace.

## 0.4.0 (2026-11-27)

- decompile, assembly_asm, symbol_asm (without pgoWorkload) and type_layout keep their results in a cache under %TEMP%/Roslynaut/Cache, by the content of the assembly and of the assemblies, .deps.json and .runtimeconfig.json next to it (or the dependencies of code compiled from source), and for listings the runtime that compiles them. A later call for the same code, from this or another server, answers at once instead of decompiling again or starting the JIT host.
- --install run through dnx registers dotnet dnx with the version that runs (such as Roslynaut@0.4.0 --yes), which downloads it again when the NuGet caches were cleared. It registered the copy in the NuGet packages folder, which clearing the caches deleted, so the agent could no longer start the server or its hooks.
- --install on Windows writes the paths of its commands with forward slashes. Agents that run a command through a shell, as Claude Code runs its hooks through Git Bash, read the backslashes as escapes, and the hooks failed.
- The server leaves out the tools that cannot work, and says why on standard error: evaluate and benchmark without ROSLYNAUT_ALLOW_EVALUATE=true, and the debug tools without netcoredbg. Agents saw them, and calling them failed.
- --install with --enable-tools or --disable-tools registers the server with those options, so the agent gets only those tools. It registered all tools.
- --install with --no-hooks registers the server alone: Claude Code gets no hooks and OpenCode no plugin, and those an earlier installation added are removed. The other agents get no hook either way.
- The server instructions fit in the 4,000 characters Claude Code keeps of them. It cut them off after the packages tools, so agents lacked the guidance for the profiling, memory, process, debugger and quality tools.
- Tool schemas take about 7% less of agents' context: optional parameters leave null out of their types and defaults, and the symbol path description they share is shorter.
- The Claude Code hooks give each hint once per session, and again after it starts anew or compacts. They repeated it on every read, grep or edit of C# code.
- --tool-descriptions and --field-descriptions serve the tools' descriptions or their parameters' in full, as their first sentence (short), in caveman style (terse, keeping identifiers and search keywords) or not at all (none), for less of agents' context, and the new tool explain_tool gives them in full for the tools an agent calls. --install registers the server with them.
- definition and signature_help expand <inheritdoc/> in the documentation they return: with its cref, path, or the member the symbol overrides or implements, its base types and interfaces. An undocumented method, property or event that overrides or implements another gets that one's documentation. They returned the tag as it was, and nothing for an undocumented override or implementation.
- symbol_source, definition and the other tools that download PDBs try a symbol server again on a later call when it answered with a server error or throttling. They took that answer as the server lacking the PDB, and until the server restarted said the assembly had no PDB.

## 0.3.2 (2026-11-23)

- A solution whose projects reference each other loads all of them when none was restored yet. The design-time builds restored in parallel, each also restoring the projects it references, and could break one another's restore (NETSDK1004): a project then loaded without its code, so tools missed it, as change_signature missed the calls in a referencing project.

## 0.3.1 (2026-11-20)

- Projects that build with the .NET 11 SDK load with their C# 15 code and the analyzers and source generators built for its compiler, such as the Razor generator. Roslynaut's compiler (Roslyn 5.9) left those out, with warnings CS1617 and CS9057 from diagnostics; it is now Roslyn 5.12. Projects on older SDKs load as before.
- The README's requirements say which SDKs Roslynaut needs to install and run, and up to which C# version it reads code.

## 0.3.0 (2026-11-18)

- --install and --uninstall take more agents: codex (Codex CLI, IDE extension and app, in ~/.codex/config.toml or under CODEX_HOME, with a tool timeout of 30 minutes for builds and tests), vscode (the user profile's mcp.json), visualstudio (~/.mcp.json), copilot (GitHub Copilot CLI, in ~/.copilot/mcp-config.json or under COPILOT_HOME), cursor (~/.cursor/mcp.json), gemini (Gemini CLI, ~/.gemini/settings.json) and junie (~/.junie/mcp/mcp.json). They get the MCP server for all projects, without a hook.
- --install codex edits config.toml in place, keeping the rest of the file, comments included.
- The README describes running Roslynaut through dnx, without installing the tool, where dotnet tool install -g fails.
- process_cpu, process_allocations and process_events take trace: a .nettrace file recorded earlier, such as by dotnet-trace collect on CI or another machine, to analyze instead of tracing a process.
- diagnostics takes aot: the trim, native AOT and single-file warnings (IL2xxx, IL3xxx) that PublishTrimmed or PublishAot would give, without changing the project or publishing.
- verify_pending lists the snapshots Verify tests received with their diffs from the verified ones, and accepts or rejects them.
- regex_test runs a .NET regular expression against sample inputs, with each match's groups and the result of a replacement, without evaluate.
- resources checks .resx files against their translations (resources a culture lacks or only it has) and finds the resources no C# code uses.
- The Claude Code and OpenCode hooks suggest resources for .resx files and verify_pending for received snapshots and after dotnet test.
- diagnostics with analyzerPackages loads packages whose analyzers are not in a roslyn* folder, where it failed with "Sequence contains no elements".
- The package is precompiled (ReadyToRun) for Windows, Linux and macOS on x64 and Arm64, so the server starts and answers its first calls sooner. It comes as a package per platform, which dotnet tool install and dnx pick, and a framework-dependent one for other platforms.
- process_events with kind Contention reports the threads that held a lock on Linux too, where it failed with "Value was either too large or too small for a UInt64".

## 0.2.1 (2026-11-13)

- Projects load with the .NET SDK's MSBuild, as dotnet build uses, instead of Visual Studio's MSBuild.exe, which failed with MSB4236 where Visual Studio Build Tools lack the .NET SDK component.
- build_problems lists each version of a conflicting assembly again, with the references that depend on it, for builds with MSBuild 18, which no longer logs them under the conflict.
- process_cpu, process_allocations and process_events stop when a process they attached to exits, and return what they recorded until then, instead of waiting out the seconds and failing with "Process is not running".
- process_cpu returns call trees up to 126 calls deep, where root and leaf failed with "A possible object cycle was detected" on trees deeper than about 30.

## 0.2.0 (2026-11-10)

- --install opencode and --uninstall opencode register Roslynaut with OpenCode, with a plugin that suggests its tools when OpenCode reads or greps C# files.
- The Claude Code hooks give better suggestions of which tools to use.
- The GitHub release carries the package with a build provenance attestation.

## 0.1.2-preview.1 (2026-11-01)

- No changes to the package: a release of the publishing workflow.

## 0.1.1 (2026-11-01)

- process_threads and the other process tools take a process's snapshot once, without a retry.

## 0.1.0 (2026-11-01)

- First release, tagged only: nuget.org starts at 0.1.1.
