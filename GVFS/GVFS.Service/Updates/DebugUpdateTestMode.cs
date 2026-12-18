#if DEBUG
using GVFS.Common.Tracing;
using Microsoft.Win32;
using System;
using System.IO;

namespace GVFS.Service.Updates
{
    internal static class DebugUpdateTestMode
    {
        internal const string RegistryPath = @"SOFTWARE\GVFS";
        internal const string RegistryValue = "UpdateTestMode";
        internal const string WarningEvent = "DebugUpdateTestMode";

        internal static object ReadMachineOptIn()
        {
            using (RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey key = machine.OpenSubKey(RegistryPath, writable: false))
            {
                return key?.GetValue(RegistryValue);
            }
        }

        internal static void Verify(string path, FileStream file, ITracer tracer, Func<object> readMachineOptIn)
        {
            if (readMachineOptIn() is not int enabled || enabled != 1)
            {
                UpdateSignatureVerifier.VerifyProduction(path, file);
                return;
            }

            // A missing log must fail closed, even in a test build.
            ArgumentNullException.ThrowIfNull(tracer);
            tracer.RelatedEvent(
                EventLevel.Warning,
                WarningEvent,
                new EventMetadata
                {
                    { "Path", path },
                    { "Message", "DEBUG UPDATE TEST MODE: Authenticode, Microsoft root, publisher, and revocation checks are disabled. Never use this mode on production machines." }
                });
        }
    }
}
#endif
