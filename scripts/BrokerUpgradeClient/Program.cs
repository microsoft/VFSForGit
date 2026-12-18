using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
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
        private const string BatchRight = "SeBatchLogonRight";
        private const string FixtureAccount = "GvfsBrokerCi";
        private const uint PolicyLookupNames = 0x800;
        private const uint PolicyCreateAccount = 0x10;
        private const uint StatusObjectNameNotFound = 0xc0000034;
        private const uint SidTypeUser = 1;
        private const int ErrorInsufficientBuffer = 122;
        private static StreamWriter log;

        private static async Task<int> Main(string[] args)
        {
            if (args.SequenceEqual(new[] { "--self-test" }))
            {
                await RunProtocolTests();
                return 0;
            }
            if (args.SequenceEqual(new[] { "--self-test-batch-right" }))
            {
                RunBatchRightTests();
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

            if (options.ContainsKey("--batch-logon-right"))
            {
                return ConfigureBatchLogonRight(options);
            }

            string resultPath = options["--result"];
            using (log = new StreamWriter(options["--log"], append: false) { AutoFlush = true })
            {
                string nonce = options["--nonce"];
                DateTime processStartUtc;
                using (Process process = Process.GetCurrentProcess())
                {
                    processStartUtc = process.StartTime.ToUniversalTime();
                }

                try
                {
                    PublishRunFile(options["--started"], nonce, processStartUtc, new { Started = true });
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

                    JsonElement finalStatus = await RunAndPoll(
                        (header, body, timeout) => Send(pipe, sid, header, body, timeout),
                        attemptId, newVersion, TimeSpan.FromMinutes(12), TimeSpan.FromSeconds(2));
                    await AssertStageRejected(pipe, sid, newInstaller, newVersion, "already exists");
                    await AssertStageRejected(pipe, sid, oldInstaller, oldVersion, "already exists");
                    AssertStandardUser(sid);
                    AssertRegistryWriteDenied();
                    PublishRunFile(resultPath, nonce, processStartUtc, new { Success = true, UserSid = sid, FinalStatus = finalStatus });
                    return 0;
                }
                catch (Exception error)
                {
                    WriteLog("Failure", new { Error = error.ToString() });
                    PublishRunFile(resultPath, nonce, processStartUtc, new { Success = false, Error = error.ToString() });
                    return 1;
                }
            }
        }

        private static int ConfigureBatchLogonRight(Dictionary<string, string> options)
        {
            string operation = options["--batch-logon-right"];
            Require(options.Count == (operation == "remove" ? 4 : 3) && options.ContainsKey("--user-sid") &&
                options.ContainsKey("--evidence") && (operation != "remove" || options.ContainsKey("--grant-evidence")),
                "Batch-right setup requires --user-sid and --evidence. Removal also requires --grant-evidence.");
            BatchRightEvidence evidence = new BatchRightEvidence
            {
                Operation = options["--batch-logon-right"],
                AccountSid = options["--user-sid"],
                AccountName = Environment.MachineName + "\\" + FixtureAccount,
                Right = BatchRight
            };
            string path = options["--evidence"];
            try
            {
                ValidateBatchOperation(evidence.Operation);
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    Require(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
                        "Batch-right setup requires an elevated administrator.");
                }

                byte[] sid = ValidateBatchAccount(evidence.AccountSid, ResolveFixtureAccountSid());
                bool removeOwnedRight = operation == "remove" &&
                    CanRemoveBatchRight(JsonSerializer.Deserialize<BatchRightEvidence>(
                        File.ReadAllText(options["--grant-evidence"])), evidence.AccountSid, evidence.AccountName);
                using (BatchRightPolicy policy = new BatchRightPolicy(evidence.Operation == "grant"))
                {
                    ApplyBatchRight(evidence.Operation, () => policy.Read(sid),
                        () => policy.Change(sid, remove: false), () => policy.Change(sid, remove: true),
                        (before, after) =>
                        {
                            evidence.BeforeRights = before;
                            evidence.AfterRights = after;
                            evidence.AddedByHelper = operation == "grant" && after != null &&
                                !before.Contains(BatchRight, StringComparer.Ordinal) && after.Contains(BatchRight, StringComparer.Ordinal);
                            WriteBatchEvidence(path, evidence);
                        }, removeOwnedRight);
                }

                evidence.Completed = true;
                WriteBatchEvidence(path, evidence);
                return 0;
            }
            catch (Exception error)
            {
                evidence.Error = error.ToString();
                Console.Error.WriteLine(error);
                try { WriteBatchEvidence(path, evidence); }
                catch (Exception writeError) { Console.Error.WriteLine("Cannot save batch-right evidence: " + writeError); }
                return 1;
            }
        }

        private static byte[] ValidateBatchAccount(string supplied, string resolvedLocalAccount)
        {
            SecurityIdentifier sid = new SecurityIdentifier(supplied);
            Require(sid.Value == supplied && sid.Value == resolvedLocalAccount &&
                sid.Value.StartsWith("S-1-5-21-", StringComparison.Ordinal) && sid.BinaryLength == 28,
                "Batch-right setup requires the exact local GvfsBrokerCi account SID.");
            byte[] binary = new byte[sid.BinaryLength];
            sid.GetBinaryForm(binary, 0);
            Require(BitConverter.ToUInt32(binary, binary.Length - sizeof(uint)) >= 1000,
                "Batch-right setup refuses built-in accounts.");
            return binary;
        }

        private static string ResolveFixtureAccountSid()
        {
            uint sidBytes = 0;
            uint domainChars = 0;
            string account = Environment.MachineName + "\\" + FixtureAccount;
            LookupAccountNameW(null, account, null, ref sidBytes, null, ref domainChars, out _);
            int error = Marshal.GetLastWin32Error();
            if (error != ErrorInsufficientBuffer) { throw new Win32Exception(error); }
            byte[] sid = new byte[checked((int)sidBytes)];
            StringBuilder domain = new StringBuilder(checked((int)domainChars));
            if (!LookupAccountNameW(null, account, sid, ref sidBytes, domain, ref domainChars, out uint kind))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            ValidateFixtureLookup(kind, domain.ToString(), Environment.MachineName);
            return new SecurityIdentifier(sid, 0).Value;
        }

        private static void ValidateFixtureLookup(uint kind, string domain, string machine)
        {
            Require(kind == SidTypeUser && string.Equals(domain, machine, StringComparison.OrdinalIgnoreCase),
                "Batch-right setup requires a local user, not a group or domain account.");
        }

        private static void ValidateBatchOperation(string operation)
        {
            Require(operation == "inspect" || operation == "grant" || operation == "remove",
                "Batch-right operation must be inspect, grant, or remove.");
        }

        private static void ApplyBatchRight(string operation, Func<string[]> read, Action grant, Action remove,
            Action<string[], string[]> checkpoint, bool removeOwnedRight = false)
        {
            ValidateBatchOperation(operation);
            string[] before = read().OrderBy(value => value, StringComparer.Ordinal).ToArray();
            checkpoint(before, null);
            if (operation == "grant")
            {
                Require(!before.Contains("SeDenyBatchLogonRight", StringComparer.Ordinal),
                    "The account explicitly denies batch logon. Setup will not remove a deny right.");
                grant();
            }
            else if (operation == "remove" && removeOwnedRight)
            {
                remove();
            }

            string[] after = operation == "inspect" ? before : read().OrderBy(value => value, StringComparer.Ordinal).ToArray();
            checkpoint(before, after);
            Require(before.Where(value => value != BatchRight).SequenceEqual(after.Where(value => value != BatchRight)),
                "An unrelated account right changed during setup.");
            if (operation != "inspect")
            {
                bool expected = operation == "grant" || (!removeOwnedRight && before.Contains(BatchRight, StringComparer.Ordinal));
                Require(after.Contains(BatchRight, StringComparer.Ordinal) == expected,
                    "The explicit batch-logon right does not match the requested operation.");
            }
        }

        private static bool CanRemoveBatchRight(BatchRightEvidence grant, string sid, string account)
        {
            Require(grant != null && grant.Completed && grant.Error == null && grant.Operation == "grant" &&
                grant.Right == BatchRight && grant.AccountSid == sid &&
                string.Equals(grant.AccountName, account, StringComparison.OrdinalIgnoreCase) &&
                grant.BeforeRights != null && grant.AfterRights != null &&
                grant.AfterRights.Contains(BatchRight, StringComparer.Ordinal),
                "Batch-right removal requires the completed grant evidence for this exact account.");
            bool added = !grant.BeforeRights.Contains(BatchRight, StringComparer.Ordinal);
            Require(grant.AddedByHelper == added, "The grant evidence has inconsistent ownership.");
            return added;
        }

        private static void WriteBatchEvidence(string path, BatchRightEvidence evidence)
        {
            string json = JsonSerializer.Serialize(evidence);
            File.WriteAllText(path, json);
            Console.WriteLine(json);
        }

        private sealed class BatchRightEvidence
        {
            public string Operation { get; set; }
            public string AccountSid { get; set; }
            public string AccountName { get; set; }
            public string Right { get; set; }
            public string[] BeforeRights { get; set; }
            public string[] AfterRights { get; set; }
            public bool Completed { get; set; }
            public bool AddedByHelper { get; set; }
            public string Error { get; set; }
        }

        private sealed class BatchRightPolicy : IDisposable
        {
            private readonly LsaPolicyHandle policy;

            public BatchRightPolicy(bool allowCreate)
            {
                LsaObjectAttributes attributes = new LsaObjectAttributes { Length = (uint)Marshal.SizeOf<LsaObjectAttributes>() };
                CheckLsa(LsaOpenPolicy(IntPtr.Zero, ref attributes,
                    PolicyLookupNames | (allowCreate ? PolicyCreateAccount : 0U), out this.policy));
            }

            public string[] Read(byte[] sid)
            {
                uint status = LsaEnumerateAccountRights(this.policy, sid, out IntPtr rights, out uint count);
                try
                {
                    if (status == StatusObjectNameNotFound) { return Array.Empty<string>(); }
                    CheckLsa(status);
                    List<string> names = new List<string>();
                    for (uint index = 0; index < count; ++index)
                    {
                        LsaUnicodeString right = Marshal.PtrToStructure<LsaUnicodeString>(
                            IntPtr.Add(rights, checked((int)index * Marshal.SizeOf<LsaUnicodeString>())));
                        names.Add(Marshal.PtrToStringUni(right.Buffer, right.Length / sizeof(char)));
                    }
                    return names.ToArray();
                }
                finally
                {
                    if (rights != IntPtr.Zero) { LsaFreeMemory(rights); }
                }
            }

            public void Change(byte[] sid, bool remove)
            {
                IntPtr buffer = Marshal.StringToHGlobalUni(BatchRight);
                try
                {
                    LsaUnicodeString right = new LsaUnicodeString
                    {
                        Buffer = buffer,
                        Length = checked((ushort)(BatchRight.Length * sizeof(char))),
                        MaximumLength = checked((ushort)((BatchRight.Length + 1) * sizeof(char)))
                    };
                    uint status = remove
                        ? LsaRemoveAccountRights(this.policy, sid, false, ref right, 1)
                        : LsaAddAccountRights(this.policy, sid, ref right, 1);
                    if (!remove || status != StatusObjectNameNotFound) { CheckLsa(status); }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }

            public void Dispose()
            {
                this.policy.Dispose();
            }
        }

        private static void CheckLsa(uint status)
        {
            if (status != 0) { throw new Win32Exception(checked((int)LsaNtStatusToWinError(status))); }
        }

        private static void PublishRunFile(string path, string nonce, DateTime processStartUtc, object result)
        {
            string pending = path + "." + Guid.NewGuid().ToString("N") + ".pending";
            try
            {
                File.WriteAllText(pending, JsonSerializer.Serialize(new
                {
                    Nonce = nonce,
                    ProcessId = Environment.ProcessId,
                    ProcessStartUtc = processStartUtc,
                    Result = result
                }));
                File.Move(pending, path);
            }
            finally
            {
                File.Delete(pending);
            }
        }

        private static async Task<JsonElement> RunAndPoll(
            Func<string, object, TimeSpan, Task<JsonElement>> request,
            string attemptId, string version, TimeSpan budget, TimeSpan interval)
        {
            try
            {
                JsonElement run = await request("RunUpdateRequest", new { AttemptId = attemptId }, TimeSpan.FromSeconds(30));
                AssertSuccess(run);
                Require(run.GetProperty("AttemptId").GetString() == attemptId, "The run attempt ID does not match.");
            }
            catch (Exception error) when (IsTransportFailure(error))
            {
                WriteLog("RunAcknowledgementLost", new { AttemptId = attemptId, Error = error.ToString() });
            }

            Stopwatch timer = Stopwatch.StartNew();
            string lastStatus = "No status response.";
            while (timer.Elapsed < budget)
            {
                TimeSpan remaining = budget - timer.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                try
                {
                    JsonElement status = await request("GetUpdateStatusRequest", new { AttemptId = attemptId },
                        remaining < TimeSpan.FromSeconds(15) ? remaining : TimeSpan.FromSeconds(15));
                    lastStatus = status.GetRawText();
                    if (status.GetProperty("State").GetInt32() == 1 || !status.GetProperty("Retryable").GetBoolean())
                    {
                        AssertSuccess(status);
                        Require(status.GetProperty("AttemptId").GetString() == attemptId, "The status attempt ID does not match.");
                        Require(status.GetProperty("ExpectedVersion").GetString() == version, "The status version does not match.");
                        string state = status.GetProperty("AttemptState").GetString();
                        Require(state != "Failed", "The broker reported a failed update: " + lastStatus);
                        Require(new[] { "Staged", "Launching", "Running", "InstallerExited", "Succeeded" }.Contains(state),
                            "Unexpected update state: " + lastStatus);
                        if (state == "Succeeded" && status.GetProperty("CleanupComplete").GetBoolean())
                        {
                            Require(status.GetProperty("InstallerExitCode").GetInt32() == 0, "The installer exit code is not zero.");
                            return status;
                        }
                    }
                }
                catch (Exception error) when (IsTransportFailure(error))
                {
                    lastStatus = error.ToString();
                    WriteLog("ServiceRestart", new { AttemptId = attemptId, Error = lastStatus });
                }

                remaining = budget - timer.Elapsed;
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining < interval ? remaining : interval);
                }
            }

            throw new TimeoutException("The update status deadline expired for attempt " + attemptId + ". Last status: " + lastStatus);
        }

        private static bool IsTransportFailure(Exception error)
        {
            return error is IOException || error is TimeoutException || error is OperationCanceledException;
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
                return await ReadResponse(stream, header, cancellation.Token);
            }
        }

        private static async Task<JsonElement> ReadResponse(Stream stream, string header, CancellationToken cancellation)
        {
            using (MemoryStream response = new MemoryStream())
            {
                byte[] buffer = new byte[1];
                while (true)
                {
                    int count = await stream.ReadAsync(buffer, cancellation);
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
                foreach (RegistryRights right in new[]
                {
                    RegistryRights.SetValue, RegistryRights.CreateSubKey, RegistryRights.ChangePermissions,
                    RegistryRights.TakeOwnership, RegistryRights.Delete
                })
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
                "WrongHeader|{\"State\":1}\x03"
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

            using (MemoryStream truncated = new MemoryStream(Encoding.UTF8.GetBytes("StageUpdateRequestResponse|{\"State\":1}")))
            {
                await ExpectFailure<IOException>(() => ReadResponse(truncated, "StageUpdateRequest", CancellationToken.None));
            }

            using (MemoryStream malformed = new MemoryStream(Encoding.UTF8.GetBytes("StageUpdateRequestResponse|{\x03")))
            {
                await ExpectFailure<JsonException>(() => ReadResponse(malformed, "StageUpdateRequest", CancellationToken.None));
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

            await RunReconciliationTests();
            RunBatchRightTests();
            Console.WriteLine("PASS: native token parsing, UTF-8/header/EOF/JSON framing, read timeout, and update reconciliation.");
        }

        private static void ExpectSynchronousFailure(Action action)
        {
            bool rejected = false;
            try { action(); }
            catch (InvalidOperationException) { rejected = true; }
            Require(rejected, "The batch-right negative probe did not fail.");
        }

        private static void RunBatchRightTests()
        {
            string sid = "S-1-5-21-1-2-3-1003";
            string account = "FIXTURE\\" + FixtureAccount;
            ValidateBatchAccount(sid, sid);
            foreach (string invalid in new[] { "S-1-5-32-545", "S-1-5-21-1-2-3-500" })
            {
                ExpectSynchronousFailure(() => ValidateBatchAccount(invalid, invalid));
            }
            ExpectSynchronousFailure(() => ValidateBatchAccount("S-1-5-21-1-2-3-1004", sid));
            ValidateFixtureLookup(1, "FIXTURE", "fixture");
            ExpectSynchronousFailure(() => ValidateFixtureLookup(4, "FIXTURE", "FIXTURE"));
            ExpectSynchronousFailure(() => ValidateFixtureLookup(1, "DOMAIN", "FIXTURE"));

            HashSet<string> rights = new HashSet<string>(StringComparer.Ordinal) { "UnrelatedRight" };
            string[] before = null;
            string[] after = null;
            int grants = 0;
            int removals = 0;
            ApplyBatchRight("grant", () => rights.ToArray(), () =>
            {
                Require(before != null && after == null, "The grant preceded the persisted before-rights checkpoint.");
                ++grants;
                rights.Add(BatchRight);
            }, () => ++removals, (prior, next) => { before = prior; after = next; });
            Require(grants == 1 && removals == 0 && after.Contains(BatchRight) && after.Contains("UnrelatedRight"),
                "The grant changed an unrelated right or failed verification.");
            BatchRightEvidence receipt = new BatchRightEvidence
            {
                Operation = "grant", AccountSid = sid, AccountName = account, Right = BatchRight,
                BeforeRights = before, AfterRights = after, Completed = true, AddedByHelper = true
            };
            bool owned = CanRemoveBatchRight(
                JsonSerializer.Deserialize<BatchRightEvidence>(JsonSerializer.Serialize(receipt)), sid, account);
            ApplyBatchRight("remove", () => rights.ToArray(), () => ++grants,
                () => { ++removals; rights.Remove(BatchRight); }, (prior, next) => { }, owned);
            Require(removals == 1 && rights.SetEquals(new[] { "UnrelatedRight" }), "Owned-right cleanup changed the wrong rights.");

            rights.Add(BatchRight);
            receipt.BeforeRights = rights.ToArray();
            receipt.AfterRights = rights.ToArray();
            receipt.AddedByHelper = false;
            ApplyBatchRight("remove", () => rights.ToArray(), () => ++grants, () => ++removals,
                (prior, next) => { }, CanRemoveBatchRight(receipt, sid, account));
            Require(removals == 1 && rights.Contains(BatchRight), "Cleanup removed a preexisting grant.");
            ApplyBatchRight("inspect", () => rights.ToArray(), () => ++grants, () => ++removals,
                (prior, next) => { });
            Require(grants == 1 && removals == 1, "The before-registration inspection changed account rights.");
            receipt.AddedByHelper = true;
            ExpectSynchronousFailure(() => CanRemoveBatchRight(receipt, sid, account));
            receipt.AddedByHelper = false;
            receipt.Completed = false;
            ExpectSynchronousFailure(() => CanRemoveBatchRight(receipt, sid, account));
            receipt.Completed = true;
            ExpectSynchronousFailure(() => CanRemoveBatchRight(receipt, "S-1-5-21-1-2-3-1004", account));
            int operations = 0;
            ExpectSynchronousFailure(() => ApplyBatchRight("SeTcbPrivilege", () => Array.Empty<string>(),
                () => ++operations, () => ++operations, (prior, next) => { }));
            ExpectSynchronousFailure(() => ApplyBatchRight("grant", () => new[] { "SeDenyBatchLogonRight" },
                () => ++operations, () => ++operations, (prior, next) => { }));
            Require(operations == 0, "Invalid setup changed account rights.");
            ExpectSynchronousFailure(() => ApplyBatchRight("grant", () => Array.Empty<string>(),
                () => ++operations, () => ++operations,
                (prior, next) => { throw new InvalidOperationException("The before-rights evidence could not be saved."); }));
            Require(operations == 0, "Setup granted a right without the before-rights evidence.");
            ExpectSynchronousFailure(() => ApplyBatchRight("grant", () => Array.Empty<string>(),
                () => { }, () => { }, (prior, next) => { }));
            int reads = 0;
            ExpectSynchronousFailure(() => ApplyBatchRight("grant",
                () => ++reads == 1 ? new[] { "UnrelatedRight" } : new[] { BatchRight },
                () => { }, () => { }, (prior, next) => { }));
            Console.WriteLine("PASS: exact account pin, before/after grant evidence, single-right verification, deny preservation, and receipt-owned cleanup.");
        }

        private static async Task ExpectFailure<T>(Func<Task<JsonElement>> action) where T : Exception
        {
            try
            {
                await action();
            }
            catch (T)
            {
                return;
            }

            throw new InvalidOperationException("The self-test expected " + typeof(T).Name + ".");
        }

        private static async Task RunReconciliationTests()
        {
            string attempt = Guid.NewGuid().ToString("N");
            string version = "2.1.1.2";
            JsonElement success = JsonSerializer.SerializeToElement(new
            {
                State = 1, AttemptId = attempt, ExpectedVersion = version,
                AttemptState = "Succeeded", CleanupComplete = true, InstallerExitCode = 0
            });
            int runs = 0;
            int polls = 0;
            JsonElement reconciled = await RunAndPoll((header, body, timeout) =>
            {
                if (header == "RunUpdateRequest")
                {
                    ++runs;
                    throw new IOException("The helper launched before the acknowledgement.");
                }

                ++polls;
                return Task.FromResult(success);
            }, attempt, version, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1));
            Require(runs == 1 && polls == 1 && reconciled.GetProperty("CleanupComplete").GetBoolean(),
                "A lost acknowledgement did not reconcile with exactly one run request.");

            int rejectedPolls = 0;
            await ExpectFailure<InvalidOperationException>(() => RunAndPoll((header, body, timeout) =>
            {
                if (header != "RunUpdateRequest")
                {
                    ++rejectedPolls;
                }

                return Task.FromResult(JsonSerializer.SerializeToElement(new { State = 2, ErrorMessage = "Explicit rejection." }));
            }, attempt, version, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1)));
            Require(rejectedPolls == 0, "An explicit run rejection did not stop the client.");

            JsonElement[] pending =
            {
                JsonSerializer.SerializeToElement(new { State = 2, Retryable = true }),
                JsonSerializer.SerializeToElement(new
                {
                    State = 1, AttemptId = attempt, ExpectedVersion = version,
                    AttemptState = "Succeeded", CleanupComplete = false, InstallerExitCode = 0
                }),
                success
            };
            int pendingIndex = 0;
            await RunAndPoll((header, body, timeout) => Task.FromResult(header == "RunUpdateRequest"
                ? JsonSerializer.SerializeToElement(new { State = 1, AttemptId = attempt })
                : pending[pendingIndex++]), attempt, version, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1));
            Require(pendingIndex == pending.Length, "The client accepted success before cleanup completed.");

            foreach (JsonElement invalid in new[]
            {
                JsonSerializer.SerializeToElement(new { State = 2, Retryable = false }),
                JsonSerializer.SerializeToElement(new
                {
                    State = 1, AttemptId = "wrong", ExpectedVersion = version, AttemptState = "Succeeded"
                }),
                JsonSerializer.SerializeToElement(new
                {
                    State = 1, AttemptId = attempt, ExpectedVersion = "2.1.1.3", AttemptState = "Succeeded"
                }),
                JsonSerializer.SerializeToElement(new
                {
                    State = 1, AttemptId = attempt, ExpectedVersion = version, AttemptState = "Failed"
                }),
                JsonSerializer.SerializeToElement(new
                {
                    State = 1, AttemptId = attempt, ExpectedVersion = version, AttemptState = "Unknown"
                }),
                JsonSerializer.SerializeToElement(new
                {
                    State = 1, AttemptId = attempt, ExpectedVersion = version,
                    AttemptState = "Succeeded", CleanupComplete = true, InstallerExitCode = 7
                })
            })
            {
                await ExpectFailure<InvalidOperationException>(() => RunAndPoll(
                    (header, body, timeout) => Task.FromResult(header == "RunUpdateRequest"
                        ? JsonSerializer.SerializeToElement(new { State = 1, AttemptId = attempt })
                        : invalid),
                    attempt, version, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1)));
            }

            await ExpectFailure<TimeoutException>(() => RunAndPoll((header, body, timeout) =>
            {
                if (header == "RunUpdateRequest")
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { State = 1, AttemptId = attempt }));
                }

                throw new IOException("The service did not return.");
            }, attempt, version, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(2)));
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(
            IntPtr token, int informationClass, IntPtr information, int informationLength, out int returnLength);

        [DllImport("advapi32.dll")]
        private static extern uint LsaOpenPolicy(IntPtr systemName, ref LsaObjectAttributes attributes,
            uint access, out LsaPolicyHandle policy);

        [DllImport("advapi32.dll")]
        private static extern uint LsaEnumerateAccountRights(LsaPolicyHandle policy, [In] byte[] sid,
            out IntPtr rights, out uint count);

        [DllImport("advapi32.dll")]
        private static extern uint LsaAddAccountRights(LsaPolicyHandle policy, [In] byte[] sid,
            ref LsaUnicodeString rights, uint count);

        [DllImport("advapi32.dll")]
        private static extern uint LsaRemoveAccountRights(LsaPolicyHandle policy, [In] byte[] sid,
            [MarshalAs(UnmanagedType.U1)] bool allRights, ref LsaUnicodeString rights, uint count);

        [DllImport("advapi32.dll")]
        private static extern uint LsaNtStatusToWinError(uint status);

        [DllImport("advapi32.dll")]
        private static extern uint LsaFreeMemory(IntPtr memory);

        [DllImport("advapi32.dll")]
        private static extern uint LsaClose(IntPtr policy);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupAccountNameW(string systemName, string accountName, [Out] byte[] sid,
            ref uint sidBytes, StringBuilder referencedDomainName, ref uint domainChars, out uint use);

        private sealed class LsaPolicyHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public LsaPolicyHandle()
                : base(ownsHandle: true)
            {
            }

            protected override bool ReleaseHandle()
            {
                return LsaClose(this.handle) == 0;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LsaObjectAttributes
        {
            public uint Length;
            public IntPtr RootDirectory;
            public IntPtr ObjectName;
            public uint Attributes;
            public IntPtr SecurityDescriptor;
            public IntPtr SecurityQualityOfService;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LsaUnicodeString
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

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
