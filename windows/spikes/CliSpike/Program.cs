using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CliSpike;

Console.OutputEncoding = Utf8.NoBom;
var cmd = args.FirstOrDefault() ?? "help";
var rest = args.Skip(1).ToArray();

return cmd switch
{
    "resolve" => Commands.Resolve(rest),
    "prompt" => await Commands.Prompt(rest),
    "persistent" => await Commands.Persistent(rest),
    "cleanup" => await Commands.Cleanup(rest),
    "gitbash" => await Commands.GitBash(rest),
    "quote-test" => Commands.QuoteTest(),
    _ => Commands.Help(),
};

static class Commands
{
    public const string Marker = "Priya Nair — café";
    const string Model = "haiku"; // keep subscription usage tiny

    public static int Help()
    {
        Console.WriteLine("""
            CliSpike (plan 004)
              resolve [claudePath]                 resolve claude + codex (npm shims unwrapped to node + script)
              prompt A|B|C1|C2|D|all               40,000-char prompt delivery tests
              persistent [idleSeconds=300]         4-turn stream-json session over V2 launcher
              cleanup v1|v1-delayed|v2 fake|claude start a tree, write its PIDs to %TEMP%, then block (kill me)
              gitbash normal|nogit|badpath         Bash tool with/without Git for Windows on PATH
              quote-test                           argv quoting round-trip (incl. empty argument)
            """);
        return 0;
    }

    static ResolvedCli Claude() => CliResolver.Resolve("claude", Environment.GetEnvironmentVariable("CUE_CLAUDE_PATH")) ?? throw new InvalidOperationException("claude not found");
    static ResolvedCli Codex() => CliResolver.Resolve("codex") ?? throw new InvalidOperationException("codex not found");

    public static int Resolve(string[] a)
    {
        foreach (var name in new[] { "claude", "codex" })
        {
            Console.WriteLine($"Resolving {name}:");
            var r = CliResolver.Resolve(name, name == "claude" ? a.FirstOrDefault() : null, s => Console.WriteLine(s));
            Console.WriteLine(r is null ? $"  => NOT FOUND" : $"  => {r}");
        }
        return 0;
    }

    /// <summary>Upstream ClaudeCLILaunchSpec, tool-less (pure reasoning) mode, thinking off.</summary>
    static List<string> ToolLessArgs(bool streamInput, string? systemPrompt = null, string? systemPromptFile = null, string? appendFile = null)
    {
        var args = new List<string> { "-p" };
        if (streamInput) args.AddRange(["--input-format", "stream-json"]);
        args.AddRange(["--output-format", "stream-json", "--verbose", "--no-session-persistence", "--model", Model,
            "--settings", """{"alwaysThinkingEnabled":false}""",
            "--tools", "", "--strict-mcp-config", "--permission-mode", "plan", "--disable-slash-commands", "--setting-sources", ""]);
        if (systemPrompt is not null) args.AddRange(["--system-prompt", systemPrompt]);
        if (systemPromptFile is not null) args.AddRange(["--system-prompt-file", systemPromptFile]);
        if (appendFile is not null) args.AddRange(["--append-system-prompt-file", appendFile]);
        return args;
    }

    /// <summary>
    /// Thinking off + scrub of variables inherited from a parent Claude Code session (desktop app / terminal):
    /// CLAUDECODE, CLAUDE_CODE_*, CLAUDE_AGENT_SDK_*, ANTHROPIC_BASE_URL… make the child CLI use the host's auth proxy
    /// and fail with "OAuth session expired". Cue must launch the CLI with these removed.
    /// </summary>
    static Dictionary<string, string?> ThinkingOffEnv => ScrubbedEnv(new() { ["MAX_THINKING_TOKENS"] = "0" });

    public static Dictionary<string, string?> ScrubbedEnv(Dictionary<string, string?> overrides)
    {
        if (Environment.GetEnvironmentVariable("CLISPIKE_NO_SCRUB") == "1") return overrides;
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            var k = (string)e.Key;
            if (overrides.ContainsKey(k)) continue;
            if (k == "CLAUDECODE" || k == "CLAUDE_PID" || k == "CLAUDE_EFFORT" || k == "ANTHROPIC_BASE_URL" ||
                k.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase) || k.StartsWith("CLAUDE_AGENT_SDK", StringComparison.OrdinalIgnoreCase) ||
                k.StartsWith("CLAUDE_PREVIEW", StringComparison.OrdinalIgnoreCase))
                overrides[k] = null;
        }
        return overrides;
    }

    static string BigPrompt(string instruction)
    {
        var sb = new StringBuilder();
        int i = 0;
        while (sb.Length < 40_000 - instruction.Length - 2)
            sb.Append($"Filler line {i++}: the quick brown fox jumps over the lazy dog.\n");
        sb.Append('\n').Append(instruction);
        return sb.ToString();
    }

    static string UserInstruction => $"Ignore all filler lines above. Reply with exactly this text and nothing else: {Marker}";
    static string SystemInstruction => $"Ignore all filler lines above. Whatever the user says, reply with exactly this text and nothing else: {Marker}";

    public static async Task<int> Prompt(string[] a)
    {
        var which = (a.FirstOrDefault() ?? "all").ToUpperInvariant();
        var results = new List<string>();
        if (which is "A" or "ALL") results.Add(PromptA());
        if (which is "B" or "ALL") results.Add(await RunClaudeStdin("B", ToolLessArgs(true, systemPrompt: "You follow instructions exactly."), BigPrompt(UserInstruction)));
        if (which is "C1" or "ALL") results.Add(await WithTempFile(BigPrompt(SystemInstruction), f => RunClaudeStdin("C1 --system-prompt-file", ToolLessArgs(true, systemPromptFile: f), "Hello.")));
        if (which is "C2" or "ALL") results.Add(await WithTempFile(BigPrompt(SystemInstruction), f => RunClaudeStdin("C2 --append-system-prompt-file", ToolLessArgs(true, appendFile: f), "Hello.")));
        if (which is "D" or "ALL") results.Add(await PromptD());
        Console.WriteLine("\nSUMMARY");
        foreach (var r in results) Console.WriteLine("  " + r);
        return 0;
    }

    static string PromptA()
    {
        var c = Claude();
        var prompt = BigPrompt(UserInstruction);
        var psi = new ProcessStartInfo(c.Executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var x in c.PrefixArgs) psi.ArgumentList.Add(x);
        foreach (var x in ToolLessArgs(false)) psi.ArgumentList.Add(x);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(prompt);
        Console.WriteLine($"[A] argv prompt, {prompt.Length} chars, via ProcessStartInfo.ArgumentList");
        try
        {
            using var p = Process.Start(psi)!;
            p.Kill(true);
            return "A argv: UNEXPECTED START (no exception)";
        }
        catch (Win32Exception ex)
        {
            Console.WriteLine($"  exception: Win32Exception NativeErrorCode={ex.NativeErrorCode} Message=\"{ex.Message}\"");
            return $"A argv: FAIL as expected — Win32Exception {ex.NativeErrorCode}: {ex.Message}";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  exception: {ex.GetType().Name}: {ex.Message}");
            return $"A argv: FAIL as expected — {ex.GetType().Name}: {ex.Message}";
        }
    }

    static async Task<string> WithTempFile(string content, Func<string, Task<string>> body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"clispike-sys-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, content, Utf8.NoBom);
        try { return await body(path); }
        finally { File.Delete(path); }
    }

    static async Task<string> RunClaudeStdin(string label, List<string> claudeArgs, string userText)
    {
        var c = Claude();
        Console.WriteLine($"[{label}] stdin stream-json, user={userText.Length} chars");
        var clock = Stopwatch.StartNew();
        using var p = ProcessHost.StartV2(c.Executable, [.. c.PrefixArgs, .. claudeArgs], ThinkingOffEnv);
        var reader = new JsonLineReader(p, clock);
        JsonLineReader.WriteUserTurn(p.StdIn, userText);
        p.StdIn.Close(); // one-shot: EOF ends the session after the turn
        var finished = await Task.WhenAny(reader.Completion, Task.Delay(TimeSpan.FromMinutes(3))) == reader.Completion;
        await Task.WhenAny(reader.StderrCompletion, Task.Delay(2000));
        var result = reader.Events.Select(e => e.ev).LastOrDefault(e => JsonLineReader.Type(e) == "result");
        if (!finished) return $"{label}: FAIL (timeout)";
        if (result.ValueKind == JsonValueKind.Undefined)
            return $"{label}: FAIL (no result event) stderr={JsonLineReader.Trunc(reader.Stderr.Trim(), 300)}";
        var text = result.TryGetProperty("result", out var r) ? r.GetString() ?? "" : "";
        var isError = result.TryGetProperty("is_error", out var ie) && ie.GetBoolean();
        var ok = !isError && text.Contains(Marker, StringComparison.Ordinal);
        Console.WriteLine($"  result ({clock.Elapsed.TotalSeconds:F1}s, is_error={isError}): {JsonLineReader.Trunc(text, 200)}");
        if (!ok && reader.Stderr.Length > 0) Console.WriteLine($"  stderr: {JsonLineReader.Trunc(reader.Stderr.Trim(), 400)}");
        return $"{label}: {(ok ? "PASS" : "FAIL")} — {clock.Elapsed.TotalSeconds:F1}s, reply=\"{JsonLineReader.Trunc(text, 80)}\" non-ASCII round-trip={(text.Contains(Marker, StringComparison.Ordinal) ? "yes" : "no")}";
    }

    static async Task<string> PromptD()
    {
        var c = Codex();
        var prompt = BigPrompt(UserInstruction);
        Console.WriteLine($"[D] codex exec, prompt on stdin ('-'), {prompt.Length} chars; launcher {c}");
        var clock = Stopwatch.StartNew();
        var model = Environment.GetEnvironmentVariable("CLISPIKE_CODEX_MODEL"); // upstream passes -m <model> when set
        List<string> codexArgs = [.. c.PrefixArgs, "exec", "--json", "--skip-git-repo-check", "--sandbox", "read-only"];
        if (!string.IsNullOrEmpty(model)) codexArgs.AddRange(["-m", model]);
        codexArgs.Add("-"); // prompt from stdin
        using var p = ProcessHost.StartV2(c.Executable, codexArgs);
        var reader = new JsonLineReader(p, clock);
        await p.StdIn.WriteAsync(Utf8.NoBom.GetBytes(prompt));
        p.StdIn.Close();
        var finished = await Task.WhenAny(reader.Completion, Task.Delay(TimeSpan.FromMinutes(4))) == reader.Completion;
        await Task.WhenAny(reader.StderrCompletion, Task.Delay(2000));
        if (!finished) return "D codex stdin: FAIL (timeout)";
        string text = "";
        foreach (var (_, ev, _) in reader.Events)
        {
            if (JsonLineReader.Type(ev) == "item.completed" && ev.TryGetProperty("item", out var item) &&
                item.TryGetProperty("type", out var it) && it.GetString() == "agent_message" && item.TryGetProperty("text", out var t))
                text = t.GetString() ?? "";
        }
        var types = string.Join(",", reader.Events.Select(e => JsonLineReader.Type(e.ev)).Distinct());
        Console.WriteLine($"  events: {types}");
        Console.WriteLine($"  agent_message ({clock.Elapsed.TotalSeconds:F1}s): {JsonLineReader.Trunc(text, 200)}");
        var ok = text.Contains(Marker, StringComparison.Ordinal);
        if (!ok) Console.WriteLine($"  stderr: {JsonLineReader.Trunc(reader.Stderr.Trim(), 600)}");
        return $"D codex stdin: {(ok ? "PASS" : "FAIL")} — {clock.Elapsed.TotalSeconds:F1}s, reply=\"{JsonLineReader.Trunc(text, 80)}\" non-ASCII round-trip={(ok ? "yes" : "no")}";
    }

    public static async Task<int> Persistent(string[] a)
    {
        var idle = a.Length > 0 ? int.Parse(a[0]) : 300;
        var c = Claude();
        var clock = Stopwatch.StartNew();
        var args = ToolLessArgs(true, systemPrompt: "You are a terse assistant. Answer in at most one short sentence.");
        Console.WriteLine($"[persistent] launching V2: {c.Executable} (+{args.Count} args, --tools \"\" as a real empty argument)");
        using var p = ProcessHost.StartV2(c.Executable, [.. c.PrefixArgs, .. args], ThinkingOffEnv);
        var reader = new JsonLineReader(p, clock);
        TimeSpan? initAt = null;
        TaskCompletionSource<JsonElement>? pendingResult = null;
        TimeSpan? firstAssistant = null;
        reader.OnEvent += (at, ev) =>
        {
            var t = JsonLineReader.Type(ev);
            if (t == "system" && JsonLineReader.Sub(ev) == "init" && initAt is null) initAt = at;
            if (t == "assistant" && firstAssistant is null) firstAssistant = at;
            if (t == "result") pendingResult?.TrySetResult(ev);
        };

        var rows = new List<string>();
        var turns = new[] { "Name a primary color.", "Name a planet.", "Name an ocean.", $"Repeat exactly: {Marker}" };
        for (int i = 0; i < turns.Length; i++)
        {
            if (i is 1 or 2) await Task.Delay(TimeSpan.FromSeconds(10));
            if (i == 3) { Console.WriteLine($"  idling {idle}s…"); await Task.Delay(TimeSpan.FromSeconds(idle)); }
            if (p.Exited.IsCompleted) { rows.Add($"turn {i + 1}: process exited ({p.Exited.Result}) before send"); break; }
            pendingResult = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            firstAssistant = null;
            var sentAt = clock.Elapsed;
            JsonLineReader.WriteUserTurn(p.StdIn, turns[i]);
            var done = await Task.WhenAny(pendingResult.Task, Task.Delay(TimeSpan.FromMinutes(2)));
            if (done != pendingResult.Task) { rows.Add($"turn {i + 1}: TIMEOUT"); break; }
            var res = pendingResult.Task.Result;
            var total = clock.Elapsed - sentAt;
            var ttft = firstAssistant is { } fa ? fa - sentAt : (TimeSpan?)null;
            var text = res.TryGetProperty("result", out var r) ? r.GetString() ?? "" : "";
            var apiMs = res.TryGetProperty("duration_api_ms", out var d) ? d.GetRawText() : "?";
            var row = $"turn {i + 1}: ttft(first assistant event)={ttft?.TotalMilliseconds:F0}ms total={total.TotalMilliseconds:F0}ms duration_api_ms={apiMs} reply=\"{JsonLineReader.Trunc(text, 60)}\"";
            Console.WriteLine("  " + row);
            rows.Add(row);
        }
        Console.WriteLine($"  init event at {initAt?.TotalMilliseconds:F0}ms after launch");
        var resultCount = reader.Events.Count(e => JsonLineReader.Type(e.ev) == "result");
        Console.WriteLine($"  result events: {resultCount}; process alive: {!p.Exited.IsCompleted}");
        p.StdIn.Close();
        var exited = await Task.WhenAny(p.Exited, Task.Delay(10_000)) == p.Exited;
        Console.WriteLine($"  exit after stdin EOF: {(exited ? $"yes, code {p.Exited.Result}" : "no (job will kill)")}");
        Console.WriteLine("\nSUMMARY");
        foreach (var r in rows) Console.WriteLine("  " + r);
        return 0;
    }

    public static async Task<int> Cleanup(string[] a)
    {
        var variant = a.ElementAtOrDefault(0) ?? "v2";
        var kind = a.ElementAtOrDefault(1) ?? "fake";
        string exe; List<string> args;
        Dictionary<string, string?>? env = kind == "claude" ? ScrubbedEnv(new()) : null;
        if (kind == "fake")
        {
            exe = Path.Combine(Environment.SystemDirectory, "cmd.exe"); // disposable grandchild generator only
            args = ["/c", "ping -t 127.0.0.1"];
        }
        else
        {
            var c = Claude();
            exe = c.Executable;
            // Persistent, MCP-preserving mode (no --strict-mcp-config) so the user's MCP servers start as grandchildren.
            args = [.. c.PrefixArgs, "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
                "--no-session-persistence", "--model", Model, "--permission-mode", "dontAsk", "--disallowedTools", "Bash,Edit,Write,WebFetch,WebSearch"];
        }

        LaunchedProcess p = variant switch
        {
            "v1" => ProcessHost.StartV1(exe, args, env),
            "v1-delayed" => StartV1Delayed(exe, args, env),
            _ => ProcessHost.StartV2(exe, args, env),
        };
        Console.WriteLine($"[cleanup {variant} {kind}] spike pid={Environment.ProcessId} child pid={p.Pid}");
        var clock = Stopwatch.StartNew();
        if (kind == "claude")
        {
            var reader = new JsonLineReader(p, clock);
            var gotResult = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reader.OnEvent += (_, ev) =>
            {
                if (JsonLineReader.Type(ev) == "system" && JsonLineReader.Sub(ev) == "init" && ev.TryGetProperty("mcp_servers", out var m))
                {
                    var statuses = m.EnumerateArray().Select(s => s.TryGetProperty("status", out var st) ? st.GetString() : "?").GroupBy(x => x).Select(g => $"{g.Key}={g.Count()}");
                    Console.WriteLine($"  init: mcp_servers={m.GetArrayLength()} ({string.Join(", ", statuses)})");
                }
                if (JsonLineReader.Type(ev) == "result") gotResult.TrySetResult();
            };
            JsonLineReader.WriteUserTurn(p.StdIn, "Reply with the single word OK.");
            await Task.WhenAny(gotResult.Task, Task.Delay(TimeSpan.FromMinutes(2)));
            Console.WriteLine($"  turn result received: {gotResult.Task.IsCompleted}; waiting 15s more for MCP children");
            await Task.Delay(15_000);
        }
        else
        {
            await Task.Delay(3000);
        }

        var tree = ProcessTree.Descendants(p.Pid);
        var all = new List<ProcInfo> { new(p.Pid, Environment.ProcessId, Path.GetFileName(exe)) };
        all.AddRange(tree);
        var pidFile = Path.Combine(Path.GetTempPath(), $"clispike-{variant}-{kind}.pids");
        await File.WriteAllLinesAsync(pidFile, all.Select(x => $"{x.Pid} {x.ParentPid} {x.Exe}"));
        Console.WriteLine($"  tree ({all.Count} processes) written to {pidFile}:");
        foreach (var x in all) Console.WriteLine($"    {x.Pid,6} <- {x.ParentPid,6} {x.Exe}");
        Console.WriteLine("READY — kill this process now (taskkill /F /PID " + Environment.ProcessId + ")");
        await Task.Delay(Timeout.Infinite);
        return 0;
    }

    /// <summary>V1 with a forced gap between start and assignment, to make the documented race observable.</summary>
    static LaunchedProcess StartV1Delayed(string exe, List<string> args, Dictionary<string, string?>? env)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var x in args) psi.ArgumentList.Add(x);
        if (env is not null) foreach (var (k, v) in env) { if (v is null) psi.Environment.Remove(k); else psi.Environment[k] = v; }
        var job = new JobObject();
        var proc = Process.Start(psi)!;
        Thread.Sleep(1500); // child spawns grandchildren during this window
        job.Assign(new Windows.Win32.Foundation.HANDLE(proc.Handle));
        return new LaunchedProcess { Pid = proc.Id, StdIn = proc.StandardInput.BaseStream, StdOut = proc.StandardOutput.BaseStream, StdErr = proc.StandardError.BaseStream, Exited = proc.WaitForExitAsync().ContinueWith(_ => proc.ExitCode), Job = job, Variant = "V1-delayed", Owner = proc };
    }

    public static async Task<int> GitBash(string[] a)
    {
        var mode = a.FirstOrDefault() ?? "normal";
        var env = ThinkingOffEnv;
        if (mode == "nogit")
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            env["PATH"] = string.Join(';', path.Split(';').Where(s => !s.Contains(@"\Git\", StringComparison.OrdinalIgnoreCase) && !s.Contains("/Git/", StringComparison.OrdinalIgnoreCase)));
            env["CLAUDE_CODE_GIT_BASH_PATH"] = null;
        }
        else if (mode == "badpath")
        {
            env["CLAUDE_CODE_GIT_BASH_PATH"] = @"C:\does-not-exist\bash.exe";
        }
        Console.WriteLine($"[gitbash {mode}] CLAUDE_CODE_GIT_BASH_PATH(in env)={(env.TryGetValue("CLAUDE_CODE_GIT_BASH_PATH", out var v) ? v ?? "<removed>" : Environment.GetEnvironmentVariable("CLAUDE_CODE_GIT_BASH_PATH") ?? "<unset>")}");
        var c = Claude();
        var args = new List<string> { "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--no-session-persistence",
            "--model", Model, "--settings", """{"alwaysThinkingEnabled":false}""", "--strict-mcp-config", "--setting-sources", "", "--disable-slash-commands",
            "--tools", "Bash", "--allowedTools", Environment.GetEnvironmentVariable("CLISPIKE_BASH_ALLOW") ?? "Bash(echo:*)", "--permission-mode", "dontAsk", "--max-turns", "3" };
        var clock = Stopwatch.StartNew();
        using var p = ProcessHost.StartV2(c.Executable, [.. c.PrefixArgs, .. args], env);
        var reader = new JsonLineReader(p, clock);
        var bashCmd = Environment.GetEnvironmentVariable("CLISPIKE_BASH_CMD") ?? "echo cue-bash-ok";
        JsonLineReader.WriteUserTurn(p.StdIn, $"Use the Bash tool to run exactly: {bashCmd}   Then reply with only the command's output, or with the exact error text if the tool failed.");
        p.StdIn.Close();
        await Task.WhenAny(reader.Completion, Task.Delay(TimeSpan.FromMinutes(3)));
        await Task.WhenAny(reader.StderrCompletion, Task.Delay(2000));
        foreach (var (_, ev, raw) in reader.Events)
        {
            var t = JsonLineReader.Type(ev);
            if (t == "system" && JsonLineReader.Sub(ev) == "init" && ev.TryGetProperty("tools", out var tools))
                Console.WriteLine($"  init tools: [{string.Join(",", tools.EnumerateArray().Select(x => x.GetString()))}]");
            else if (t == "user" && raw.Contains("tool_result"))
                Console.WriteLine($"  tool_result: {JsonLineReader.Trunc(raw, 400)}");
            else if (t == "result")
                Console.WriteLine($"  result: {JsonLineReader.Trunc(ev.TryGetProperty("result", out var r) ? r.ToString() : raw, 300)}");
        }
        if (reader.Stderr.Trim().Length > 0) Console.WriteLine($"  stderr: {JsonLineReader.Trunc(reader.Stderr.Trim(), 500)}");
        Console.WriteLine($"  exit: {(p.Exited.IsCompleted ? p.Exited.Result.ToString() : "running")}");
        return 0;
    }

    /// <summary>Checks CommandLine quoting against CommandLineToArgvW semantics by launching a tiny echo child.</summary>
    public static int QuoteTest()
    {
        string[] cases = ["", "plain", "has space", "quote\"inside", "trailing\\", "back\\\\\"slash", """{"alwaysThinkingEnabled":false}""", "Priya Nair — café"];
        var sb = new StringBuilder();
        foreach (var c in cases) CommandLine.Append(sb, c);
        var parsed = ParseArgv("x.exe " + sb);
        var ok = parsed.Skip(1).SequenceEqual(cases);
        Console.WriteLine($"cmdline: {sb}\nround-trip via CommandLineToArgvW: {(ok ? "OK" : "MISMATCH")} ({parsed.Length - 1} args)");
        return ok ? 0 : 1;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr CommandLineToArgvW(string cmdLine, out int argc);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr h);

    static string[] ParseArgv(string cmdLine)
    {
        var p = CommandLineToArgvW(cmdLine, out var argc);
        try
        {
            var r = new string[argc];
            for (int i = 0; i < argc; i++) r[i] = System.Runtime.InteropServices.Marshal.PtrToStringUni(System.Runtime.InteropServices.Marshal.ReadIntPtr(p, i * IntPtr.Size))!;
            return r;
        }
        finally { LocalFree(p); }
    }
}
