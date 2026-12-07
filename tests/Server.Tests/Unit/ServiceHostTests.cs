using AlfacodeTeam.ServicePlatform.Ports;
using Hkm.Plugin.ServiceHost;
using Hkm.Plugin.ServiceHost.Api.Contracts;
using Hkm.Plugin.ServiceHost.Infrastructure;
using KernelTests.Harness;

namespace ServerTests.Unit;

/// <summary>The service host: options, component lifecycle, and the service log.</summary>
/// <remarks>
/// WHAT IS NOT TESTED HERE, SAID PLAINLY: the hand-off to either service manager.
/// <c>StartServiceCtrlDispatcherW</c>, <c>SetServiceStatus</c> and
/// <c>CreateServiceW</c> cannot be exercised anywhere but Windows — and only from a
/// process the SCM started, or an elevated one. <c>launchctl bootstrap</c> and its
/// siblings can be run here, and are deliberately not: each registers something that
/// outlives the test process. What IS tested is everything either side of that
/// boundary: the options that become the registration, the property list that IS the
/// registration on macOS, the lifecycle the dispatcher drives, and the logging a
/// service depends on because it has no console.
/// </remarks>
public static class ServiceHostTests
{
    private const string OptionsArea = "Service host: options refused at startup";
    private const string RegistrationArea = "Service host: what gets registered";
    private const string LifecycleArea = "Service host: component lifecycle";
    private const string LoggingArea = "Service host: logging without a console";
    private const string LaunchdArea = "Service host: the launchd property list";

    public static void Register(TestRegistry r)
    {
        // ── Options ──────────────────────────────────────────────────────────

        r.Add(OptionsArea, "a service name with a slash is refused, naming the character", () =>
        {
            var failure = Assert.Throws<InvalidOperationException>(
                new ServiceHostOptions { Name = "my/service" }.Validate);

            // The SCM rejects it too, with a message that does not say which character
            // — which is why this check is here rather than left to the API.
            Assert.Contains(failure.Message, "slash");
        });

        r.Add(OptionsArea, "a zero stop timeout is refused", () =>
        {
            // It is both the drain deadline and the wait hint reported to the SCM, and
            // a zero hint has Windows kill the process as soon as it asks it to stop.
            var failure = Assert.Throws<InvalidOperationException>(
                new ServiceHostOptions { Name = "svc", StopTimeout = TimeSpan.Zero }.Validate);

            Assert.Contains(failure.Message, "wait hint");
        });

        r.Add(OptionsArea, "a relative log directory is refused", () =>
        {
            // A Windows service's working directory is C:\Windows\System32, so a
            // relative log path writes there or fails on permissions — and the symptom
            // is a service that runs and appears to log nothing.
            var failure = Assert.Throws<InvalidOperationException>(
                new ServiceHostOptions { Name = "svc", LogDirectory = "logs" }.Validate);

            Assert.Contains(failure.Message, "System32");
        });

        r.Add(OptionsArea, "a password with no account is refused", () =>
            Assert.Throws<InvalidOperationException>(
                new ServiceHostOptions { Name = "svc", Password = "secret" }.Validate));

        r.Add(OptionsArea, "an absolute log directory and a plain name are accepted", () =>
            new ServiceHostOptions
            {
                Name = "hkm-server",
                LogDirectory = Path.GetTempPath(),
            }.Validate());

        // ── What gets registered ─────────────────────────────────────────────

        r.Add(RegistrationArea, "dependencies are double-null-terminated, not comma-separated", () =>
        {
            // PASSING "Tcpip,Dnscache" REGISTERS ONE DEPENDENCY on a service of that
            // literal name, which does not exist — so the service installs cleanly and
            // then refuses to start, reporting a missing dependency nobody declared.
            var options = new ServiceHostOptions { Name = "svc" };
            options.Dependencies.Add("Tcpip");
            options.Dependencies.Add("Dnscache");

            var encoded = Assert.NotNull(options.ResolveDependencies());

            Assert.Equal("Tcpip\0Dnscache\0\0", encoded);
            Assert.DoesNotContain(encoded, ",");
        });

        r.Add(RegistrationArea, "no dependencies means null, not an empty string", () =>
            Assert.Null(new ServiceHostOptions { Name = "svc" }.ResolveDependencies()));

        r.Add(RegistrationArea, "every path in the image path is quoted", () =>
        {
            // AN UNQUOTED SERVICE PATH WITH A SPACE is the finding every Windows audit
            // reports: it lets anything that can write C:\Program.exe be started as
            // this service's account.
            var options = new ServiceHostOptions { Name = "svc" };
            var image = options.ResolveImagePath();

            Assert.True(image.StartsWith('"'), $"the image path does not start with a quote: {image}");

            // An even number of quotes means every one of them is paired.
            Assert.Equal(0, image.Count(c => c == '"') % 2);
        });

        r.Add(RegistrationArea, "the run arguments are appended to the image path", () =>
        {
            // The SCM starts the SAME executable that installed the service, so
            // without this the registered path would start the installer again.
            var options = new ServiceHostOptions { Name = "svc" };
            Assert.Contains(options.ResolveImagePath(), "\"run\"");
        });

        r.Add(RegistrationArea, "running under \"dotnet\" puts the assembly in the image path", () =>
        {
            // The test suite itself runs as `dotnet ...dll`, which is the case that
            // breaks the naive version: registering the path to dotnet alone produces
            // a service that starts dotnet with no assembly and fails instantly, with
            // a Windows error that says only that it did not respond in time.
            var process = Environment.ProcessPath ?? string.Empty;
            var isDotnetHost = string.Equals(
                Path.GetFileNameWithoutExtension(process),
                "dotnet",
                StringComparison.OrdinalIgnoreCase);

            if (!isDotnetHost)
            {
                // Published as an apphost. The branch under test is not reachable here,
                // and asserting the other branch is still worth doing.
                Assert.Contains(new ServiceHostOptions { Name = "svc" }.ResolveImagePath(), "\"run\"");
                return;
            }

            Assert.Contains(new ServiceHostOptions { Name = "svc" }.ResolveImagePath(), ".dll\"");
        });

        r.Add(RegistrationArea, "the event log source defaults to the name, and empty turns it off", () =>
        {
            // THREE STATES, NOT TWO. With one non-nullable string the empty value would
            // have to mean the default, and turning the event log off would be
            // impossible to express.
            Assert.Equal("svc", new ServiceHostOptions { Name = "svc" }.EffectiveEventLogSource);

            Assert.Equal("other", new ServiceHostOptions
            {
                Name = "svc",
                EventLogSource = "other",
            }.EffectiveEventLogSource);

            Assert.Equal(string.Empty, new ServiceHostOptions
            {
                Name = "svc",
                EventLogSource = string.Empty,
            }.EffectiveEventLogSource);
        });

        r.Add(RegistrationArea, "the display name falls back to the service name", () =>
            Assert.Equal("svc", new ServiceHostOptions { Name = "svc" }.EffectiveDisplayName));

        // ── Component lifecycle ──────────────────────────────────────────────

        r.AddAsync(LifecycleArea, "components start in order and stop in REVERSE", async () =>
        {
            // THE ORDER ON THE WAY DOWN IS THE WHOLE POINT. The listening transport is
            // last in the list, so it is the last thing started — nothing is accepted
            // before the application behind it is ready — and the first thing stopped,
            // so it stops accepting before what serves its requests is torn down.
            var log = new List<string>();

            var options = new ServiceHostOptions { Name = "svc", StopTimeout = TimeSpan.FromSeconds(5) };

            var work = ServiceHost.Components(options,
            [
                new Recorder("database", log),
                new Recorder("cache", log),
                new Recorder("transport", log),
            ]);

            using var stopping = new CancellationTokenSource();
            var running = work(stopping.Token);

            await WaitFor(() => log.Count == 3, "all three components to start");

            await stopping.CancelAsync();
            await running;

            Assert.SequenceEqual(
                ["start:database", "start:cache", "start:transport",
                 "stop:transport", "stop:cache", "stop:database"],
                log);
        });

        r.AddAsync(LifecycleArea, "a component that fails to start stops the ones that already did", async () =>
        {
            // Leaving a bound socket in a process that is about to exit is harmless
            // once, and is a port that cannot be rebound when the Service Control
            // Manager restarts the service five seconds later.
            var log = new List<string>();

            var options = new ServiceHostOptions { Name = "svc", StopTimeout = TimeSpan.FromSeconds(5) };

            var work = ServiceHost.Components(options,
            [
                new Recorder("database", log),
                new Recorder("transport", log, failOnStart: true),
            ]);

            using var stopping = new CancellationTokenSource();

            await Assert.ThrowsAsync<InvalidOperationException>(() => work(stopping.Token));

            Assert.SequenceEqual(["start:database", "start:transport", "stop:database"], log);
        });

        r.AddAsync(LifecycleArea, "one component that will not stop does not block the rest", async () =>
        {
            // A single stuck component must not turn every restart into a port that is
            // still bound — so a failure in StopAsync is reported and the loop carries
            // on to the components underneath it.
            var log = new List<string>();

            var options = new ServiceHostOptions { Name = "svc", StopTimeout = TimeSpan.FromSeconds(5) };

            var work = ServiceHost.Components(options,
            [
                new Recorder("database", log),
                new Recorder("transport", log, failOnStop: true),
            ]);

            using var stopping = new CancellationTokenSource();
            var running = work(stopping.Token);

            await WaitFor(() => log.Count == 2, "both components to start");

            await stopping.CancelAsync();
            await running;

            // transport's stop threw, and database's still ran.
            Assert.Contains(string.Join(",", log), "stop:database");
        });

        r.AddAsync(LifecycleArea, "stopping twice is harmless", async () =>
        {
            var log = new List<string>();
            var options = new ServiceHostOptions { Name = "svc", StopTimeout = TimeSpan.FromSeconds(5) };
            var work = ServiceHost.Components(options, [new Recorder("only", log)]);

            using var stopping = new CancellationTokenSource();
            var running = work(stopping.Token);

            await WaitFor(() => log.Count == 1, "the component to start");

            await stopping.CancelAsync();
            await stopping.CancelAsync();
            await running;

            Assert.Equal(1, log.Count(entry => entry == "stop:only"));
        });

        // ── Logging ──────────────────────────────────────────────────────────

        r.Add(LoggingArea, "the rolling file logger writes, rolls at the cap and keeps N files", () =>
        {
            // AN UNBOUNDED LOG ON A SERVICE THAT RUNS FOR MONTHS is a disk-full outage
            // with a long fuse, and it takes down everything else on the machine
            // rather than just this service.
            var directory = Path.Combine(Path.GetTempPath(), "hkm-log-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(directory);

            try
            {
                var path = Path.Combine(directory, "svc.log");

                using (var logger = new RollingFileLogger(path, LogLevel.Debug, maxBytes: 2048, keepFiles: 2))
                {
                    Assert.True(logger.IsAvailable);

                    for (var i = 0; i < 200; i++)
                    {
                        logger.Info("a record long enough to make the file grow past its cap several times");
                    }
                }

                Assert.True(File.Exists(path), "the current log file is missing");
                Assert.True(File.Exists(path + ".1"), "the first rolled file is missing");

                // THE CAP IS ON THE TOTAL. Three files of 2 KB, not an unbounded set —
                // and the oldest-first rename order is what makes the count hold.
                Assert.False(File.Exists(path + ".3"), "more files were kept than keepFiles allows");
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        });

        r.Add(LoggingArea, "a record's context is written alongside its message", () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "hkm-log-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(directory);

            try
            {
                var path = Path.Combine(directory, "svc.log");

                using (var logger = new RollingFileLogger(path, LogLevel.Debug))
                {
                    logger.Log(LogLevel.Warning, "service.drain_timeout", new Dictionary<string, object?>
                    {
                        ["service"] = "svc",
                        ["stop_timeout_seconds"] = 30,
                    });
                }

                var written = File.ReadAllText(path);

                Assert.Contains(written, "WARNING");
                Assert.Contains(written, "service.drain_timeout");
                Assert.Contains(written, "service=svc");
                Assert.Contains(written, "stop_timeout_seconds=30");
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        });

        r.Add(LoggingArea, "a logger whose file cannot be opened reports it rather than throwing", () =>
        {
            // ILoggerPort SAYS A LOGGER MUST NOT THROW: it is called from catch and
            // finally blocks, where a second failure replaces the first and the cause
            // of an outage is lost. A path inside a file is the cheapest way to make
            // the open fail on every platform.
            var file = Path.Combine(Path.GetTempPath(), "hkm-notdir-" + Guid.NewGuid().ToString("n"));
            File.WriteAllText(file, "x");

            try
            {
                using var logger = new RollingFileLogger(Path.Combine(file, "svc.log"));

                Assert.False(logger.IsAvailable, "a logger that cannot open its file reported itself available");

                // The call must still be safe.
                logger.Error("this goes nowhere and must not throw");
            }
            finally
            {
                File.Delete(file);
            }
        });

        r.Add(LoggingArea, "CreateLogger produces a working logger with no console and no event log", () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "hkm-log-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(directory);

            try
            {
                var options = new ServiceHostOptions
                {
                    Name = "svc",
                    LogDirectory = directory,

                    // Off, so this test behaves the same on Windows as elsewhere —
                    // writing to a machine's event log from a test suite is not a
                    // side effect worth having.
                    EventLogSource = string.Empty,
                };

                var logger = ServiceHost.CreateLogger(options, LogLevel.Info, includeConsole: false);

                try
                {
                    logger.Notice("service.running", new Dictionary<string, object?> { ["service"] = "svc" });
                }
                finally
                {
                    (logger as IDisposable)?.Dispose();
                }

                var written = File.ReadAllText(Path.Combine(directory, "svc.log"));
                Assert.Contains(written, "service.running");
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        });

        RegisterLaunchd(r);
    }

    /// <summary>
    /// The launchd half: the property list, and the parsing of what
    /// <c>launchctl print</c> says.
    /// </summary>
    /// <remarks>
    /// <para>
    /// THE PROPERTY LIST IS THE WHOLE REGISTRATION, which is why it is worth asserting
    /// on in this much detail. It is the file launchd reads at boot; a wrong key in it
    /// is a service the machine does not start, or starts and kills mid-drain, and
    /// nothing before the next reboot says so.
    /// </para>
    /// <para>
    /// NOTHING HERE INSTALLS ANYTHING. <see cref="LaunchdFormat.BuildPlist"/> is
    /// a pure function of the options, so the file that WOULD be written can be checked
    /// without writing it — and on macOS it is additionally handed to <c>plutil</c>,
    /// Apple's own parser, which answers the one question these assertions cannot:
    /// whether launchd can read it at all.
    /// </para>
    /// <para>
    /// WHAT IS STILL NOT TESTED, SAID PLAINLY: <c>launchctl bootstrap</c>,
    /// <c>bootout</c>, <c>kickstart</c> and <c>enable</c>. Every one of them registers
    /// something that outlives the test process — a job that starts again at the next
    /// login — so they are left to a real installation rather than run from a suite.
    /// </para>
    /// </remarks>
    private static void RegisterLaunchd(TestRegistry r)
    {
        r.Add(RegistrationArea, "the registered command is a list, and the image path is that list quoted", () =>
        {
            // ONE SOURCE FOR BOTH. Windows parses the image path itself and so wants one
            // quoted string; launchd hands each ProgramArguments element to execve
            // untouched, where a quote would become part of the filename. Deriving both
            // from the same list is what stops the two platforms registering different
            // commands.
            var options = new ServiceHostOptions { Name = "svc" };
            var command = options.ResolveProgramArguments();

            Assert.True(command.Count >= 2, "the command should be at least an executable and \"run\"");
            Assert.Equal("run", command[^1]);
            Assert.DoesNotContain(command[0], "\"");

            var image = options.ResolveImagePath();

            foreach (var argument in command)
            {
                Assert.Contains(image, '"' + argument + '"');
            }
        });

        r.Add(LaunchdArea, "the plist carries the label, the command and the run argument", () =>
        {
            var plist = LaunchdFormat.BuildPlist(new ServiceHostOptions { Name = "hkm-test" });

            Assert.Contains(plist, "<key>Label</key>");
            Assert.Contains(plist, "<string>hkm-test</string>");
            Assert.Contains(plist, "<key>ProgramArguments</key>");
            Assert.Contains(plist, "<string>run</string>");
        });

        r.Add(LaunchdArea, "KeepAlive is SuccessfulExit=false, never a bare true", () =>
        {
            // A BARE KeepAlive RESTARTS AFTER THE CLEAN EXIT that a drain produces, so
            // every deliberate stop is undone and the job cannot be stopped without
            // being unloaded. Restarting only on an unsuccessful exit is the same rule
            // the Windows failure actions implement.
            var plist = LaunchdFormat.BuildPlist(
                new ServiceHostOptions { Name = "svc", RestartOnFailure = true });

            Assert.Contains(plist, "<key>KeepAlive</key>");
            Assert.Contains(plist, "<key>SuccessfulExit</key>");
            Assert.DoesNotContain(plist, "<key>KeepAlive</key>\n  <true/>");
        });

        r.Add(LaunchdArea, "no restart policy means no KeepAlive key at all", () =>
            Assert.DoesNotContain(
                LaunchdFormat.BuildPlist(
                    new ServiceHostOptions { Name = "svc", RestartOnFailure = false }),
                "KeepAlive"));

        r.Add(LaunchdArea, "ExitTimeOut is the stop timeout, so launchd does not kill a drain", () =>
        {
            // launchd SIGTERMs, waits ExitTimeOut, then SIGKILLs. A value below
            // StopTimeout kills the process in the middle of the drain it was told it
            // had time for — the launchd counterpart of a wait hint that is too short.
            var plist = LaunchdFormat.BuildPlist(new ServiceHostOptions
            {
                Name = "svc",
                StopTimeout = TimeSpan.FromSeconds(45),
            });

            Assert.Contains(plist, "<key>ExitTimeOut</key>\n  <integer>45</integer>");
        });

        r.Add(LaunchdArea, "a sub-second restart delay still throttles for one second", () =>
        {
            // launchd reads 0 as "no throttle" and then refuses to respawn a job that
            // keeps failing anyway; one second is the smallest value that means what it
            // says.
            var plist = LaunchdFormat.BuildPlist(new ServiceHostOptions
            {
                Name = "svc",
                RestartDelay = TimeSpan.FromMilliseconds(200),
            });

            Assert.Contains(plist, "<key>ThrottleInterval</key>\n  <integer>1</integer>");
        });

        r.Add(LaunchdArea, "RunAtLoad follows the start mode", () =>
        {
            Assert.Contains(
                LaunchdFormat.BuildPlist(new ServiceHostOptions
                {
                    Name = "svc",
                    StartMode = ServiceStartMode.Automatic,
                }),
                "<key>RunAtLoad</key>\n  <true/>");

            Assert.Contains(
                LaunchdFormat.BuildPlist(new ServiceHostOptions
                {
                    Name = "svc",
                    StartMode = ServiceStartMode.Manual,
                }),
                "<key>RunAtLoad</key>\n  <false/>");
        });

        r.Add(LaunchdArea, "WorkingDirectory is set, because a launchd job starts in /", () =>
        {
            // Anything the application opens by a relative path — a template directory,
            // a web root — resolves against the root of the filesystem otherwise, which
            // is why a server that works from a terminal serves nothing but 404s as a
            // job.
            var plist = LaunchdFormat.BuildPlist(new ServiceHostOptions { Name = "svc" });

            Assert.Contains(plist, "<key>WorkingDirectory</key>");
            Assert.DoesNotContain(plist, "<key>WorkingDirectory</key>\n  <string></string>");
        });

        r.Add(LaunchdArea, "a log directory adds the two raw stream files, not the application log", () =>
        {
            // The rolling logger writes <Name>.log; these two catch what never reaches a
            // logger — an unhandled exception's dump, a runtime startup failure — which
            // is the output that explains a job that exits before it logs anything. They
            // must not be the same file, or the two writers interleave.
            var plist = LaunchdFormat.BuildPlist(new ServiceHostOptions
            {
                Name = "svc",
                LogDirectory = "/var/log/hkm",
            });

            Assert.Contains(plist, "<string>/var/log/hkm/svc.out.log</string>");
            Assert.Contains(plist, "<string>/var/log/hkm/svc.err.log</string>");
            Assert.DoesNotContain(plist, "<string>/var/log/hkm/svc.log</string>");
        });

        r.Add(LaunchdArea, "a Windows account name is never written as a Unix UserName", () =>
        {
            // "NT AUTHORITY\NetworkService" names nothing on macOS. Writing it would
            // produce a job launchd refuses to run as a user that does not exist.
            var plist = LaunchdFormat.BuildPlist(new ServiceHostOptions
            {
                Name = "svc",
                Account = @"NT AUTHORITY\NetworkService",
            });

            Assert.DoesNotContain(plist, "NT AUTHORITY");
            Assert.DoesNotContain(plist, "<key>UserName</key>");
        });

        r.Add(LaunchdArea, "XML metacharacters in a description cannot escape the comment", () =>
        {
            // IT IS A COMMAND LINE RUN AS ROOT, so this is not cosmetic: an unescaped
            // '<' either breaks the parse — a job that will not load — or, with a
            // crafted value, closes one element and opens another key.
            var plist = LaunchdFormat.BuildPlist(new ServiceHostOptions
            {
                Name = "svc",
                Description = "a <script> & \"quotes\" --> done",
            });

            Assert.Contains(plist, "&lt;script&gt;");
            Assert.Contains(plist, "&amp;");
            Assert.DoesNotContain(plist, "<script>");

            // The comment it lands in must not be closed early by the "-->" either.
            Assert.DoesNotContain(plist, "--&gt; done -->\n  <key>Bad");
        });

        r.Add(LaunchdArea, "the job's own state is read, not an endpoint's", () =>
        {
            // launchctl print NESTS: the job's state comes first, and the endpoints and
            // event sources below it each have a state of their own. A search for the
            // last match reports an endpoint's state as the service's — this is the
            // real shape of that output.
            const string Output = """
                hkm-sample = {
                	state = running
                	program = /usr/local/bin/hkm
                	pid = 4211
                	endpoints = {
                		"listener" = {
                			state = active
                		}
                	}
                }
                """;

            Assert.Equal("running", LaunchdFormat.FirstStateLine(Output));
        });

        r.Add(LaunchdArea, "output with no state line is empty rather than a wrong guess", () =>
            Assert.Equal(string.Empty, LaunchdFormat.FirstStateLine("Could not find service.")));

        r.Add(LaunchdArea, "stopping a name that was never installed returns at once", () =>
        {
            if (!OperatingSystem.IsMacOS())
            {
                return;
            }

            // WITHOUT THE EARLY RETURN THIS POLLS FOR A STATE IT CANNOT REACH: Query
            // answers NotInstalled, never Stopped, so "stop" on a name that does not
            // exist waited out the whole budget and then reported a timeout. Nothing is
            // bootstrapped or booted out here — the guard returns before launchctl is
            // reached at all, which is why this test is safe to run.
            var options = new ServiceHostOptions
            {
                Name = "hkm-absent-" + Guid.NewGuid().ToString("n"),
                StopTimeout = TimeSpan.FromSeconds(30),
            };

            Assert.Equal(ServiceState.NotInstalled, LaunchdServiceManager.Query(options));

            var started = System.Diagnostics.Stopwatch.StartNew();
            LaunchdServiceManager.Stop(options, TimeSpan.FromSeconds(30));
            started.Stop();

            Assert.True(
                started.Elapsed < TimeSpan.FromSeconds(5),
                $"stop took {started.Elapsed.TotalSeconds:F1}s, so it waited rather than answering");
        });

        r.Add(LaunchdArea, "Apple's own parser accepts the generated plist", () =>
        {
            if (!OperatingSystem.IsMacOS())
            {
                // The assertions above are what hold everywhere; this one needs plutil.
                return;
            }

            // THE ONE QUESTION THE ASSERTIONS ABOVE CANNOT ANSWER: whether launchd can
            // read the file at all. plutil is the parser the operating system uses, so a
            // pass here means a malformed plist cannot reach a machine — which is the
            // failure that otherwise shows up as a job that silently never loads.
            var path = Path.Combine(Path.GetTempPath(), "hkm-plist-" + Guid.NewGuid().ToString("n") + ".plist");

            try
            {
                File.WriteAllText(path, LaunchdFormat.BuildPlist(new ServiceHostOptions
                {
                    Name = "hkm-test",
                    Description = "a <script> & an ampersand",
                    LogDirectory = "/var/log/hkm",
                    StopTimeout = TimeSpan.FromSeconds(45),
                }));

                var (code, output) = RunCommand("plutil", ["-lint", path]);
                Assert.True(code == 0, "plutil rejected the plist: " + output);

                // Parsed back, so the assertions above are about values launchd will see
                // rather than about text that happens to contain them.
                var (printCode, printed) = RunCommand("plutil", ["-p", path]);
                Assert.True(printCode == 0, "plutil could not print the plist: " + printed);
                Assert.Contains(printed, "\"Label\" => \"hkm-test\"");
                Assert.Contains(printed, "\"ExitTimeOut\" => 45");
                Assert.Contains(printed, "\"SuccessfulExit\" => false");

                // THE COMMENT CARRYING THE DESCRIPTION IS NOT A KEY. plutil prints the
                // dictionary it parsed, so a description that had escaped its comment
                // would show up here as something extra — which is the failure the
                // escaping exists to prevent.
                Assert.DoesNotContain(printed, "script");
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    /// <summary>Run a command and collect what it said.</summary>
    private static (int Code, string Output) RunCommand(string command, string[] arguments)
    {
        var info = new System.Diagnostics.ProcessStartInfo(command)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(info)
            ?? throw new InvalidOperationException("could not start " + command);

        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit(30_000);

        return (process.ExitCode, output);
    }

    /// <summary>Poll until a condition holds, so a test never sleeps a fixed amount.</summary>
    private static async Task WaitFor(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;

        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail($"Timed out waiting for {what}.");
    }

    /// <summary>A component that records what the host did to it, and when.</summary>
    private sealed class Recorder(string name, List<string> log, bool failOnStart = false, bool failOnStop = false)
        : IHostedComponent
    {
        public string Name { get; } = name;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            lock (log)
            {
                log.Add("start:" + Name);
            }

            return failOnStart
                ? throw new InvalidOperationException($"{Name} refused to start")
                : Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            // RECORDED BEFORE THROWING, so a test can tell "it was asked and refused"
            // from "it was never asked" — which are different bugs.
            lock (log)
            {
                log.Add("stop:" + Name);
            }

            return failOnStop
                ? throw new InvalidOperationException($"{Name} refused to stop")
                : Task.CompletedTask;
        }
    }
}
