using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;

namespace NetAnything;

/// <summary>
/// Calls into a library through the call host: a process of its own, on the runtime the library targets, that
/// answers one call per line. The library never runs in the tool's own process.
/// </summary>
public static partial class AppRun
{
    private static readonly JsonSerializerOptions HostJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record HostReply(string Id, string[] Lines, string? Error, string? Member = null);

    private static async Task<RunResult> RunLibraryAsync(Workspace workspace, Config config, IReadOnlyDictionary<string, string>? appEnvironment, IReadOnlyList<Exchange>? storedAnswers, bool changedApp)
    {
        var requests = workspace.Requests;
        await BuildAsync(workspace, config, appEnvironment);
        var assembly = LibraryAssembly(workspace, config, changedApp);
        var runtime = (changedApp ? config.RuntimeAfter ?? config.Runtime : config.Runtime) ?? TargetFramework(assembly);

        var databases = new Databases(config, appEnvironment, workspace.RepoDirectory);
        await ResetDatabasesAsync(config, databases, workspace.RepoDirectory, appEnvironment);
        await using var standIns = await StandIns.StartAsync(config, storedAnswers);
        var files = new WatchedFiles(workspace.RepoDirectory, config.Files ?? []);
        var printed = new AppOutput();
        Process? host = null;
        Watched.TryAdd(files, 0);
        try
        {
            var mark = $"<net-anything {Guid.NewGuid():N}> ";
            lock (RestoreGate)
            {
                ThrowIfStopping();
                host = StartHost(runtime, assembly, workspace.RepoDirectory, appEnvironment, standIns, printed, mark);
                _running = host;
            }

            var written = new List<string>();
            var ready = await ReadLineAsync(host, mark, TimeSpan.FromSeconds(config.ReadyTimeoutSeconds), written);
            if (ready is null || !ready.StartsWith('{'))
            {
                throw new AppStartException($"The call host could not load {Path.GetRelativePath(workspace.RepoDirectory, assembly)} on {runtime}{(ready is null ? "" : ": " + ready)}. Is that runtime installed?");
            }

            var responses = new List<Response>();
            var state = Databases.Empty;
            if (databases.Any || standIns.Any)
            {
                state = databases.Any ? databases.Read() : state;
                responses.Add(new Response(Response.StartStep, 0, new Dictionary<string, string>(), [], null,
                    Database: databases.Any ? Databases.Changes(Databases.Empty, state) : null,
                    Outgoing: standIns.Any ? standIns.TakeCalls() : null));
            }

            var hostGone = false;
            foreach (var step in requests)
            {
                var response = new Response(step.Id, 0, new Dictionary<string, string>(), [], null, Call: true);
                if (hostGone)
                {
                    response = response with { Error = "not run: the call host stopped at an earlier step" };
                }
                else
                {
                    var call = JsonSerializer.Serialize(new { step.Id, step.New, step.Call, step.On, step.Args, step.Save, step.Signature, step.Culture }, HostJson);
                    await host.StandardInput.WriteLineAsync(call);
                    await host.StandardInput.FlushAsync();
                    written.Clear();
                    var line = await ReadLineAsync(host, mark, TimeSpan.FromSeconds(config.StepTimeoutSeconds), written);
                    if (line is null)
                    {
                        // A call that never returns, or one that took the process down (a stack overflow, Environment.Exit).
                        hostGone = true;
                        response = response with
                        {
                            Error = host.HasExited
                                ? $"the call ended the call host (exit code {host.ExitCode})"
                                : $"the call did not return within {config.StepTimeoutSeconds} seconds",
                        };
                        if (!host.HasExited)
                        {
                            host.Kill(entireProcessTree: true);
                        }
                    }
                    else
                    {
                        var reply = JsonSerializer.Deserialize<HostReply>(line, HostJson)!;
                        // What the library wrote straight to standard output is part of what the call did.
                        response = reply.Error is not null
                            ? response with { Error = reply.Error }
                            : response with { Body = string.Join('\n', reply.Lines.Concat(written.Select(text => "stdout: " + text))), Member = reply.Member };
                    }
                }

                response = response with { Files = files.TakeChanges() };
                if (databases.Any)
                {
                    var now = databases.Read();
                    response = response with { Database = Databases.Changes(state, now) };
                    state = now;
                }

                if (standIns.Any)
                {
                    response = response with { Outgoing = standIns.TakeCalls() };
                }

                responses.Add(response);
            }

            if (standIns.Unreachable.Count > 0)
            {
                throw new ToolException($"The real service could not be reached: {string.Join(", ", standIns.Unreachable)}. It is needed once, while recording.");
            }

            if (databases.Any)
            {
                var numbered = Databases.NumberGuids([.. responses.Select(response => response.Database ?? [])]);
                responses = [.. responses.Select((response, index) => response with { Database = numbered[index] })];
            }

            return new RunResult(responses, standIns.Captured);
        }
        catch (ToolException failure)
        {
            failure.AppOutput = printed.Lines();
            throw;
        }
        finally
        {
            lock (RestoreGate)
            {
                _running = null;
                try
                {
                    if (host is { HasExited: false })
                    {
                        host.StandardInput.Close();
                        if (!host.WaitForExit(5000))
                        {
                            host.Kill(entireProcessTree: true);
                        }
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or AggregateException or System.ComponentModel.Win32Exception or IOException)
                {
                    // Part of it could not be stopped; the folders are put back regardless.
                }
                finally
                {
                    if (Watched.TryRemove(files, out _))
                    {
                        files.Restore();
                    }
                }
            }

            host?.Dispose();
        }
    }

    /// <summary>
    /// Lists the public API of the library in the config, the way steps name it; with <paramref name="codeOnly"/> only
    /// the members coverage counts.
    /// </summary>
    public static async Task<IReadOnlyList<string>> DescribeLibraryAsync(Workspace workspace, IReadOnlyDictionary<string, string>? appEnvironment, bool codeOnly = false)
    {
        var config = workspace.Config;
        if (!config.IsLibrary)
        {
            throw new ToolException($"{Workspace.FolderName}/config.json does not describe a library (\"kind\": \"library\").");
        }

        await BuildAsync(workspace, config, appEnvironment);
        var assembly = LibraryAssembly(workspace, config, changedApp: false);
        var start = HostStart(config.Runtime ?? TargetFramework(assembly), assembly, workspace.RepoDirectory, appEnvironment);
        start.ArgumentList.Insert(1, codeOnly ? "--list-code" : "--list");
        using var host = Process.Start(start) ?? throw new ToolException("The call host did not start.");
        host.StandardInput.Close();
        var output = await host.StandardOutput.ReadToEndAsync();
        var errors = await host.StandardError.ReadToEndAsync();
        await host.WaitForExitAsync();
        return host.ExitCode == 0
            ? output.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n')
            : throw new ToolException($"The call host could not read the library: {errors.Trim()}");
    }

    private static string LibraryAssembly(Workspace workspace, Config config, bool changedApp)
    {
        var relative = changedApp ? config.AssemblyAfter ?? config.Assembly! : config.Assembly!;
        var path = Path.GetFullPath(Path.Combine(workspace.RepoDirectory, relative));
        return File.Exists(path)
            ? path
            : throw new AppStartException($"{relative} does not exist after the build command ran. Check assembly{(changedApp ? "After" : "")} in {Workspace.FolderName}/config.json.");
    }

    /// <summary>The runtime a library was built for, from its TargetFrameworkAttribute (".NETCoreApp,Version=v8.0" is net8.0).</summary>
    public static string TargetFramework(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference)
            {
                continue;
            }

            var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference
                || metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent).Name) != "TargetFrameworkAttribute")
            {
                continue;
            }

            var value = metadata.GetBlobReader(attribute.Value);
            value.ReadUInt16();
            var name = value.ReadSerializedString() ?? "";
            var version = name.Split("Version=v").ElementAtOrDefault(1);
            if (name.StartsWith(".NETCoreApp,", StringComparison.Ordinal) && version is not null)
            {
                return "net" + version;
            }

            throw new ToolException($"{Path.GetFileName(assemblyPath)} targets {name}. Set runtime (and runtimeAfter) in {Workspace.FolderName}/config.json to the runtime it should be called on, such as net8.0.");
        }

        throw new ToolException($"{Path.GetFileName(assemblyPath)} does not say which runtime it targets. Set runtime (and runtimeAfter) in {Workspace.FolderName}/config.json, such as net8.0.");
    }

    private static ProcessStartInfo HostStart(string runtime, string assembly, string repoDirectory, IReadOnlyDictionary<string, string>? appEnvironment)
    {
        var host = Path.Combine(AppContext.BaseDirectory, "callhost", runtime, "net-anything-callhost.dll");
        if (!File.Exists(host))
        {
            var available = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "callhost"))
                ? string.Join(", ", Directory.GetDirectories(Path.Combine(AppContext.BaseDirectory, "callhost")).Select(Path.GetFileName))
                : "none";
            throw new ToolException($"There is no call host for {runtime} (available: {available}).");
        }

        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = repoDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(host);
        start.ArgumentList.Add(assembly);
        foreach (var (name, value) in appEnvironment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        // The runtime the library targets, at its latest patch; never a newer major, whatever the environment says.
        start.Environment["DOTNET_ROLL_FORWARD"] = "LatestPatch";
        start.Environment["DOTNET_NOLOGO"] = "1";
        return start;
    }

    private static Process StartHost(string runtime, string assembly, string repoDirectory, IReadOnlyDictionary<string, string>? appEnvironment, StandIns standIns, AppOutput printed, string mark)
    {
        var start = HostStart(runtime, assembly, repoDirectory, appEnvironment);
        foreach (var name in start.Environment.Keys.ToList())
        {
            start.Environment[name] = standIns.Expand(start.Environment[name] ?? "");
        }

        start.Environment["NETANYTHING_CALLHOST_MARK"] = mark;

        var host = Process.Start(start) ?? throw new ToolException("The call host did not start.");
        // Standard output is the protocol, read line by line; standard error is kept to explain a failure.
        host.ErrorDataReceived += (_, line) => printed.Keep(line.Data);
        host.BeginErrorReadLine();
        return host;
    }

    /// <summary>
    /// The next protocol line (without its mark), or null when the host closed its output or did not answer in time.
    /// Lines without the mark were written by the library itself, past Console.Out; they go to <paramref name="written"/>.
    /// The time limit does not rely on cancelling the read, which a synchronous pipe may ignore.
    /// </summary>
    private static async Task<string?> ReadLineAsync(Process host, string mark, TimeSpan timeout, List<string>? written = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                return null;
            }

            string? line;
            try
            {
                // After a timeout the host is stopped, so the read left behind never meets another one.
                line = await host.StandardOutput.ReadLineAsync().WaitAsync(left);
            }
            catch (TimeoutException)
            {
                return null;
            }

            if (line is null)
            {
                return null;
            }

            // A write without a line end runs into the protocol line that follows it.
            var at = line.IndexOf(mark, StringComparison.Ordinal);
            if (at >= 0)
            {
                if (at > 0)
                {
                    written?.Add(line[..at]);
                }

                return line[(at + mark.Length)..];
            }

            written?.Add(line);
        }
    }
}
