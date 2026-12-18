using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BrokerUpgradeClient
{
    internal static class Program
    {
        private const string AdministratorsSid = "S-1-5-32-544";
        private const string BatchLogonSid = "S-1-5-3";
        private const string NetworkLogonSid = "S-1-5-2";
        private const int TokenGroupsInformation = 2;
        private const int TokenElevationTypeInformation = 18;
        private const int TokenElevationInformation = 20;
        private const int TokenIntegrityLevelInformation = 25;
        private const int DefaultElevationType = 1;
        private const int MediumIntegrityRid = 8192;
        private static StreamWriter log;

        private static async Task<int> Main(string[] args)
        {
            if (args.SequenceEqual(new[] { "--self-test" }))
            {
                await RunProtocolTests();
                return 0;
            }

            Dictionary<string, string> options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < args.Length; i += 2)
            {
                if (i + 1 >= args.Length || !args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    throw new ArgumentException("Supply named argument/value pairs, or --self-test.");
                }

                options.Add(args[i], args[i + 1]);
            }

            string resultPath = options["--result"];
            using (log = new StreamWriter(options["--log"], append: false) { AutoFlush = true })
            {
                try
                {
                    string sid = options["--user-sid"];
                    string oldVersion = options["--old-version"];
                    string newVersion = options["--new-version"];
                    string oldInstaller = options["--old-installer"];
                    string newInstaller = options["--new-installer"];
                    string wrongProduct = options["--wrong-product"];
                    string pipe = "GVFS.Service.pipe";
                    AssertStandardUser(sid);
                    AssertRegistryWriteDenied();

                    await AssertStageRejected(pipe, sid, wrongProduct, newVersion, "product");
                    await AssertStageRejected(pipe, sid, oldInstaller, oldVersion, "already exists");

                    JsonElement stage = await Send(pipe, sid, "StageUpdateRequest",
                        new { InstallerPath = newInstaller, ExpectedVersion = newVersion }, TimeSpan.FromMinutes(3));
                    AssertSuccess(stage);
                    string attemptId = stage.GetProperty("AttemptId").GetString();
                    Require(Guid.TryParseExact(attemptId, "N", out Guid id) && id != Guid.Empty, "Invalid stage attempt ID.");
                    Require(stage.GetProperty("AttemptState").GetString() == "Staged", "The package did not reach Staged.");
                    Require(stage.GetProperty("ExpectedVersion").GetString() == newVersion, "The staged version does not match.");

                    JsonElement run = await Send(pipe, sid, "RunUpdateRequest", new { AttemptId = attemptId }, TimeSpan.FromSeconds(30));
                    AssertSuccess(run);
                    Require(run.GetProperty("AttemptId").GetString() == attemptId, "The run attempt ID does not match.");

                    Stopwatch timer = Stopwatch.StartNew();
                    JsonElement finalStatus = default;
                    while (timer.Elapsed < TimeSpan.FromMinutes(12))
                    {
                        JsonElement status;
                        try
                        {
                            status = await Send(pipe, sid, "GetUpdateStatusRequest",
                                new { AttemptId = attemptId }, TimeSpan.FromSeconds(15));
                        }
                        catch (Exception error) when (error is IOException || error is TimeoutException || error is OperationCanceledException)
                        {
                            WriteLog("ServiceRestart", new { ElapsedSeconds = timer.Elapsed.TotalSeconds, Error = error.ToString() });
                            await Task.Delay(TimeSpan.FromSeconds(2));
                            continue;
                        }

                        if (status.GetProperty("State").GetInt32() != 1 && status.GetProperty("Retryable").GetBoolean())
                        {
                            await Task.Delay(TimeSpan.FromSeconds(2));
                            continue;
                        }

                        AssertSuccess(status);
                        Require(status.GetProperty("AttemptId").GetString() == attemptId, "The status attempt ID does not match.");
                        Require(status.GetProperty("ExpectedVersion").GetString() == newVersion, "The status version does not match.");
                        string state = status.GetProperty("AttemptState").GetString();
                        Require(state != "Failed", "The broker reported a failed update: " + status.GetRawText());
                        if (state == "Succeeded" && status.GetProperty("CleanupComplete").GetBoolean())
                        {
                            Require(status.GetProperty("InstallerExitCode").GetInt32() == 0, "The installer exit code is not zero.");
                            finalStatus = status;
                            break;
                        }

                        Require(new[] { "Staged", "Launching", "Running", "InstallerExited", "Succeeded" }.Contains(state),
                            "Unexpected update state: " + status.GetRawText());
                        await Task.Delay(TimeSpan.FromSeconds(2));
                    }

                    Require(finalStatus.ValueKind != JsonValueKind.Undefined, "The update status did not finish within 12 minutes.");
                    await AssertStageRejected(pipe, sid, newInstaller, newVersion, "already exists");
                    await AssertStageRejected(pipe, sid, oldInstaller, oldVersion, "already exists");
                    AssertStandardUser(sid);
                    AssertRegistryWriteDenied();
                    File.WriteAllText(resultPath, JsonSerializer.Serialize(new { Success = true, UserSid = sid, FinalStatus = finalStatus }));
                    return 0;
                }
                catch (Exception error)
                {
                    WriteLog("Failure", new { Error = error.ToString() });
                    File.WriteAllText(resultPath, JsonSerializer.Serialize(new { Success = false, Error = error.ToString() }));
                    return 1;
                }
            }
        }

        private static async Task AssertStageRejected(string pipe, string sid, string installer, string version, string phrase)
        {
            JsonElement response = await Send(pipe, sid, "StageUpdateRequest",
                new { InstallerPath = installer, ExpectedVersion = version }, TimeSpan.FromMinutes(3));
            Require(response.GetProperty("State").GetInt32() == 2, "The broker accepted a prohibited package.");
            string error = response.GetProperty("ErrorMessage").GetString();
            Require(error != null && error.Contains(phrase, StringComparison.OrdinalIgnoreCase),
                "The package failed for an unexpected reason: " + response.GetRawText());
            Require(!response.TryGetProperty("AttemptId", out JsonElement attempt) || attempt.ValueKind == JsonValueKind.Null,
                "The rejected stage returned an attempt ID.");
        }

        private static async Task<JsonElement> Send(string pipe, string sid, string header, object body, TimeSpan timeout)
        {
            AssertStandardUser(sid);
            WriteLog("Request", new { Header = header, Body = body });
            JsonElement response = await Exchange(pipe, header, body, timeout);
            WriteLog("Response", new { Header = header, Body = response });
            AssertStandardUser(sid);
            return response;
        }

        private static async Task<JsonElement> Exchange(string pipe, string header, object body, TimeSpan timeout)
        {
            using (CancellationTokenSource cancellation = new CancellationTokenSource(timeout))
            using (NamedPipeClientStream stream = new NamedPipeClientStream(
                ".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation))
            {
                await stream.ConnectAsync(cancellation.Token);
                byte[] request = Encoding.UTF8.GetBytes(header + "|" + JsonSerializer.Serialize(body) + "\x03");
                await stream.WriteAsync(request, cancellation.Token);
                await stream.FlushAsync(cancellation.Token);
                using (MemoryStream response = new MemoryStream())
                {
                    byte[] buffer = new byte[1];
                    while (true)
                    {
                        int count = await stream.ReadAsync(buffer, cancellation.Token);
                        if (count == 0)
                        {
                            throw new IOException("The service closed the pipe before the response terminator.");
                        }

                        if (buffer[0] == 3)
                        {
                            break;
                        }

                        response.WriteByte(buffer[0]);
                        Require(response.Length <= 1024 * 1024, "The pipe response exceeds one MiB.");
                    }

                    string wire = Encoding.UTF8.GetString(response.ToArray());
                    string prefix = header + "Response|";
                    Require(wire.StartsWith(prefix, StringComparison.Ordinal), "Unexpected response header: " + wire);
                    using (JsonDocument document = JsonDocument.Parse(wire.Substring(prefix.Length)))
                    {
                        return document.RootElement.Clone();
                    }
                }
            }
        }

        private static void AssertSuccess(JsonElement response)
        {
            Require(response.GetProperty("State").GetInt32() == 1, "The broker request failed: " + response.GetRawText());
        }

        private static void AssertStandardUser(string expectedSid)
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                Dictionary<string, uint> groups = ReadTokenGroups(identity);
                int elevation = ReadTokenInteger(identity, TokenElevationInformation);
                int elevationType = ReadTokenInteger(identity, TokenElevationTypeInformation);
                int integrity = ReadIntegrityLevel(identity);
                WriteLog("Token", new
                {
                    ProcessId = Environment.ProcessId,
                    UserSid = identity.User.Value,
                    Groups = groups,
                    Elevated = elevation,
                    ElevationType = elevationType,
                    IntegrityRid = integrity
                });
                Require(identity.User.Value == expectedSid, "The client did not use the test user's real logon.");
                Require(groups.ContainsKey(BatchLogonSid) && !groups.ContainsKey(NetworkLogonSid),
                    "The client did not use a local batch-logon token.");
                Require(!groups.ContainsKey(AdministratorsSid), "The token contains the Administrators SID, including deny-only membership.");
                Require(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator), "The client token is administrative.");
                Require(elevation == 0 && elevationType == DefaultElevationType, "The token is elevated or belongs to a split-token administrator.");
                Require(integrity <= MediumIntegrityRid, "The client integrity level exceeds Medium.");
            }
        }

        private static Dictionary<string, uint> ReadTokenGroups(WindowsIdentity identity)
        {
            GetTokenInformation(identity.AccessToken.DangerousGetHandle(), TokenGroupsInformation, IntPtr.Zero, 0, out int size);
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(identity.AccessToken.DangerousGetHandle(), TokenGroupsInformation, buffer, size, out _))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                int count = Marshal.ReadInt32(buffer);
                int offset = Marshal.OffsetOf<TokenGroups>(nameof(TokenGroups.FirstGroup)).ToInt32();
                Dictionary<string, uint> groups = new Dictionary<string, uint>(StringComparer.Ordinal);
                for (int i = 0; i < count; ++i)
                {
                    SidAndAttributes group = Marshal.PtrToStructure<SidAndAttributes>(
                        IntPtr.Add(buffer, offset + (i * Marshal.SizeOf<SidAndAttributes>())));
                    groups.Add(new SecurityIdentifier(group.Sid).Value, group.Attributes);
                }

                return groups;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static int ReadTokenInteger(WindowsIdentity identity, int informationClass)
        {
            IntPtr buffer = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                if (!GetTokenInformation(identity.AccessToken.DangerousGetHandle(), informationClass, buffer, sizeof(int), out _))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                return Marshal.ReadInt32(buffer);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static void AssertRegistryWriteDenied()
        {
            using (RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                foreach (RegistryRights right in new[] { RegistryRights.SetValue, RegistryRights.CreateSubKey })
                {
                    bool denied = false;
                    try
                    {
                        using (RegistryKey writable = machine.OpenSubKey(
                            @"SOFTWARE\GVFS", RegistryKeyPermissionCheck.ReadWriteSubTree, right))
                        {
                            Require(writable != null, "The machine opt-in registry key is absent.");
                        }
                    }
                    catch (Exception error) when (error is UnauthorizedAccessException || error is SecurityException)
                    {
                        denied = true;
                        WriteLog("RegistryWriteDenied", new
                        {
                            RegistryView = "Registry64",
                            Key = @"HKLM\SOFTWARE\GVFS",
                            Right = right.ToString(),
                            Error = error.GetType().Name
                        });
                    }

                    Require(denied, "The standard user can open the opt-in registry key for " + right + " access.");
                }
            }
        }

        private static int ReadIntegrityLevel(WindowsIdentity identity)
        {
            GetTokenInformation(identity.AccessToken.DangerousGetHandle(), TokenIntegrityLevelInformation, IntPtr.Zero, 0, out int size);
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(identity.AccessToken.DangerousGetHandle(), TokenIntegrityLevelInformation, buffer, size, out _))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                SecurityIdentifier integrity = new SecurityIdentifier(Marshal.ReadIntPtr(buffer));
                return int.Parse(integrity.Value.Split('-').Last(), System.Globalization.CultureInfo.InvariantCulture);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static void WriteLog(string kind, object body)
        {
            string line = JsonSerializer.Serialize(new { Utc = DateTime.UtcNow, Kind = kind, Data = body });
            Console.WriteLine(line);
            log?.WriteLine(line);
        }

        private static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        private static async Task RunProtocolTests()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                Dictionary<string, uint> groups = ReadTokenGroups(identity);
                foreach (IdentityReference group in identity.Groups)
                {
                    Require(groups.ContainsKey(group.Value), "The native token parser lost a group.");
                }

                Require(ReadTokenInteger(identity, TokenElevationInformation) >= 0, "The token elevation parser failed.");
                Require(ReadIntegrityLevel(identity) > 0, "The token integrity parser failed.");
            }

            foreach (string response in new[]
            {
                "StageUpdateRequestResponse|{\"State\":1,\"ErrorMessage\":\"UTF-8: café | value\"}\x03",
                "WrongHeader|{\"State\":1}\x03",
                "StageUpdateRequestResponse|{\"State\":1}"
            })
            {
                string pipe = "GVFS.BrokerUpgradeClient.SelfTest." + Guid.NewGuid().ToString("N");
                using (CancellationTokenSource serverDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (NamedPipeServerStream server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                {
                    Task<JsonElement> exchange = Exchange(pipe, "StageUpdateRequest",
                        new { InstallerPath = @"C:\client.exe", ExpectedVersion = "2.1.1.2" }, TimeSpan.FromSeconds(5));
                    await server.WaitForConnectionAsync(serverDeadline.Token);
                    StringBuilder request = new StringBuilder();
                    byte[] buffer = new byte[1];
                    while (await server.ReadAsync(buffer, serverDeadline.Token) == 1 && buffer[0] != 3)
                    {
                        request.Append((char)buffer[0]);
                    }

                    Require(request.ToString().StartsWith("StageUpdateRequest|", StringComparison.Ordinal), "Incorrect request frame.");
                    byte[] bytes = Encoding.UTF8.GetBytes(response);
                    await server.WriteAsync(bytes, serverDeadline.Token);
                    await server.FlushAsync(serverDeadline.Token);
                    server.Disconnect();
                    bool rejected = false;
                    try
                    {
                        JsonElement parsed = await exchange;
                        if (response.Contains("café", StringComparison.Ordinal))
                        {
                            Require(parsed.GetProperty("ErrorMessage").GetString() == "UTF-8: café | value", "The UTF-8 response changed.");
                        }
                    }
                    catch (Exception error) when ((error is IOException || error is InvalidOperationException) &&
                        !response.Contains("café", StringComparison.Ordinal))
                    {
                        rejected = true;
                    }

                    Require(rejected == !response.Contains("café", StringComparison.Ordinal), "Incorrect response acceptance.");
                }
            }

            string silentPipe = "GVFS.BrokerUpgradeClient.SelfTest." + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource serverDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            using (NamedPipeServerStream server = new NamedPipeServerStream(silentPipe, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                Task<JsonElement> exchange = Exchange(silentPipe, "GetUpdateStatusRequest", new { AttemptId = "unused" }, TimeSpan.FromSeconds(1));
                await server.WaitForConnectionAsync(serverDeadline.Token);
                bool timedOut = false;
                try
                {
                    await exchange;
                }
                catch (OperationCanceledException)
                {
                    timedOut = true;
                }

                Require(timedOut, "The silent pipe did not time out.");
            }

            Console.WriteLine("PASS: native token parsing, UTF-8 framing, response header rejection, incomplete response rejection, and read timeout.");
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(
            IntPtr token, int informationClass, IntPtr information, int informationLength, out int returnLength);

        [StructLayout(LayoutKind.Sequential)]
        private struct SidAndAttributes
        {
            public IntPtr Sid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenGroups
        {
            public uint Count;
            public SidAndAttributes FirstGroup;
        }
    }
}
