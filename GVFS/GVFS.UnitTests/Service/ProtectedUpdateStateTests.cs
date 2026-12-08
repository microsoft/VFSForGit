using GVFS.Platform.Windows;
using GVFS.Common;
using GVFS.Service.Updates;
using NUnit.Framework;
using Microsoft.Win32.SafeHandles;
using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class ProtectedUpdateStateTests
    {
        private string parent;
        private string root;
        private SecurityIdentifier owner;
        private SecurityFloorStore store;

        [SetUp]
        public void SetUp()
        {
            this.owner = WindowsIdentity.GetCurrent().User;
            this.parent = Path.Combine(Path.GetTempPath(), "GVFS.PackageTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.parent);
            this.root = Path.Combine(this.parent, "broker");
            this.store = new SecurityFloorStore(this.root, this.owner);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(this.parent, true);
        }

        [Test]
        public void OlderBrokerCannotLowerPersistedFloor()
        {
            Version high = new Version(2, 1, 500, 1);
            Version low = new Version(2, 1, 100, 1);
            Assert.That(this.store.Ratchet(high), Is.EqualTo(high));
            SecurityFloorStore restartedBroker = new SecurityFloorStore(this.root, this.owner);
            Assert.That(restartedBroker.Ratchet(low), Is.EqualTo(high));
            Assert.That(File.ReadAllText(Path.Combine(this.root, SecurityFloorStore.FloorFileName)), Is.EqualTo(high.ToString()));
            Assert.That(restartedBroker.Ratchet(new Version(2, 1, 600, 1)), Is.EqualTo(new Version(2, 1, 600, 1)));
        }

        [TestCase("")]
        [TestCase("2.1")]
        [TestCase("02.1.100.1")]
        [TestCase("2.1.100.1\n")]
        [TestCase("not a version")]
        [TestCase("2.1.65536.1")]
        public void CorruptFloorDoesNotInitializeOrOverwriteState(string content)
        {
            this.Initialize();
            string path = Path.Combine(this.root, SecurityFloorStore.FloorFileName);
            File.WriteAllText(path, content);
            Assert.Throws<InvalidDataException>(() => this.store.Ratchet(new Version(1, 0, 0, 0)));
            Assert.That(File.ReadAllText(path), Is.EqualTo(content));
        }

        [Test]
        public void UnreadableStateDoesNotFallBackToCompiledFloor()
        {
            this.Initialize();
            string path = Path.Combine(this.root, SecurityFloorStore.FloorFileName);
            using (FileStream held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<ProtectedStateBusyException>(() => this.store.Ratchet(new Version(1, 0, 0, 0)));
            }

            Assert.That(this.store.Ratchet(new Version(1, 0, 0, 0)), Is.EqualTo(new Version(2, 1, 100, 1)));
        }

        [Test]
        public void AnotherWriterCannotRaceTheRatchet()
        {
            this.Initialize();
            using (FileStream held = new FileStream(Path.Combine(this.root, SecurityFloorStore.LockFileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<ProtectedStateBusyException>(() => this.store.Ratchet(new Version(2, 1, 900, 1)));
            }

            Assert.That(this.store.Ratchet(new Version(1, 0, 0, 0)), Is.EqualTo(new Version(2, 1, 100, 1)));
        }

        [Test]
        public void NewRootHasPrivateProtectedAclAndStateInheritsIt()
        {
            this.Initialize();
            DirectorySecurity security = new DirectoryInfo(this.root).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            Assert.That(security.AreAccessRulesProtected, Is.True);
            Assert.That(ProtectedDirectory.HasSafeAccess(security, true, this.owner, out string error), Is.True, error);
            FileSecurity state = new FileInfo(Path.Combine(this.root, SecurityFloorStore.FloorFileName))
                .GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            Assert.That(ProtectedDirectory.HasSafeAccess(state, false, this.owner, out error), Is.True, error);
            Assert.That(state.GetAccessRules(true, true, typeof(SecurityIdentifier)).Count, Is.GreaterThan(0));
        }

        [Test]
        public void ExistingUnsafeRootIsRejectedWithoutAclRepair()
        {
            this.Initialize();
            DirectoryInfo directory = new DirectoryInfo(this.root);
            DirectorySecurity security = directory.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            directory.SetAccessControl(security);
            Assert.Throws<UnauthorizedAccessException>(() => this.store.Ratchet(new Version(1, 0, 0, 0)));
            Assert.That(ProtectedDirectory.HasSafeAccess(
                directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), true, this.owner, out _), Is.False);
        }

        [Test]
        public void UnsafeStateAclIsRejectedWithoutOverwritingFloor()
        {
            this.Initialize();
            string path = Path.Combine(this.root, SecurityFloorStore.FloorFileName);
            FileInfo file = new FileInfo(path);
            FileSecurity security = file.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Write, AccessControlType.Allow));
            file.SetAccessControl(security);
            Assert.Throws<UnauthorizedAccessException>(() => this.store.Ratchet(new Version(2, 1, 900, 1)));
            Assert.That(File.ReadAllText(path), Is.EqualTo("2.1.100.1"));
        }

        [Test]
        public void FailedStateWriteIsNotSuccess()
        {
            this.Initialize();
            string path = Path.Combine(this.root, SecurityFloorStore.FloorFileName);
            File.SetAttributes(path, FileAttributes.ReadOnly);
            try
            {
                Assert.Throws<IOException>(() => this.store.Ratchet(new Version(2, 1, 900, 1)));
                Assert.That(File.ReadAllText(path), Is.EqualTo("2.1.100.1"));
                Assert.That(Directory.GetFiles(this.root, "floor-*"), Is.Empty);
            }
            finally
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }
        }

        [Test]
        public void LinkedRootIsRejectedWithoutTouchingTarget()
        {
            string outside = Path.Combine(this.parent, "outside");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "sentinel"), "unchanged");
            Assert.That(DirectoryJunction.TryCreateOrUpdate(this.root, outside, out string error), Is.True, error);
            try
            {
                Assert.Throws<IOException>(() => this.store.Ratchet(new Version(1, 0, 0, 0)));
                Assert.That(Directory.GetFiles(outside), Has.Length.EqualTo(1));
            }
            finally
            {
                Directory.Delete(this.root);
            }
        }

        [Test]
        public void ProductionAclPolicyRejectsUserOwnershipAndNullDacl()
        {
            SecurityIdentifier unrelatedUser = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
            DirectorySecurity userOwned = new DirectorySecurity();
            userOwned.SetOwner(unrelatedUser);
            userOwned.SetAccessRuleProtection(true, false);
            userOwned.AddAccessRule(new FileSystemAccessRule(unrelatedUser, FileSystemRights.FullControl, AccessControlType.Allow));
            Assert.That(ProtectedDirectory.HasSafeAccess(userOwned, true, out _), Is.False);

            DirectorySecurity absentDacl = new DirectorySecurity();
            absentDacl.SetSecurityDescriptorSddlForm("O:SYD:NO_ACCESS_CONTROL");
            Assert.That(ProtectedDirectory.HasSafeAccess(absentDacl, true, out _), Is.False);
        }

        [Test]
        public void PrivateRootRejectsUntrustedChildInheritance()
        {
            DirectorySecurity security = new DirectorySecurity();
            security.SetOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.InheritOnly,
                AccessControlType.Allow));
            Assert.That(ProtectedDirectory.HasSafeAccess(security, true, out _), Is.False);
        }

        [Test]
        public void EmptyProtectedDirectoryCannotBeRenamedWhilePinned()
        {
            using (ProtectedDirectory pinned = ProtectedDirectory.OpenOrCreate(this.root, this.owner))
            {
                Assert.Throws<IOException>(() => Directory.Move(this.root, this.root + "-renamed"));
            }
        }

        [Test]
        public void ProductionDescriptorIsPrivateAndAcceptsOnlySystemAndAdministrators()
        {
            DirectorySecurity security = ProtectedDirectory.CreateSecurity(null);
            Assert.That(security.AreAccessRulesProtected, Is.True);
            Assert.That(security.GetOwner(typeof(SecurityIdentifier)).Value, Is.EqualTo("S-1-5-18"));
            AuthorizationRuleCollection rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            Assert.That(rules.Count, Is.EqualTo(2));
            foreach (FileSystemAccessRule rule in rules)
            {
                Assert.That(rule.IdentityReference.Value, Is.AnyOf("S-1-5-18", "S-1-5-32-544"));
                Assert.That(rule.FileSystemRights, Is.EqualTo(FileSystemRights.FullControl));
                Assert.That(rule.InheritanceFlags, Is.EqualTo(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit));
            }

            Assert.That(ProtectedDirectory.HasSafeAccess(security, true, out string error), Is.True, error);
        }

        [TestCase("WD")]
        [TestCase("DC")]
        [TestCase("DT")]
        [TestCase("DC")]
        [TestCase("CR")]
        [TestCase("WO")]
        [TestCase("GW")]
        [TestCase("GA")]
        public void WritableAncestorsAreRejected(string rights)
        {
            DirectorySecurity security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm($"O:SYD:P(A;;FA;;;SY)(A;;{rights};;;BU)");
            Assert.That(ProtectedDirectory.HasSafeAccess(security, false, out _), Is.False);
        }

        [Test]
        public void WindowsProtectedParentAndVolumeRootRulesAreAccepted()
        {
            const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
            DirectorySecurity parent = new DirectorySecurity();
            parent.SetSecurityDescriptorSddlForm(
                $"O:{TrustedInstaller}D:P(A;;FA;;;{TrustedInstaller})(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;GRGX;;;BU)(A;OICIIO;GA;;;CO)");
            Assert.That(ProtectedDirectory.HasSafeAccess(parent, false, out string error), Is.True, error);

            DirectorySecurity volume = new DirectorySecurity();
            volume.SetSecurityDescriptorSddlForm($"O:{TrustedInstaller}D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;LC;;;AU)(A;OICIIO;GWGRGXSD;;;AU)");
            Assert.That(ProtectedDirectory.HasSafeAccess(volume, false, null, out error, true), Is.True, error);
            Assert.That(ProtectedDirectory.HasSafeAccess(volume, false, out _), Is.False);
        }

        [Test]
        public void PrivateFilesRejectUntrustedReadersAndEmptyDacls()
        {
            FileSecurity readable = new FileSecurity();
            readable.SetSecurityDescriptorSddlForm("O:SYD:P(A;;FA;;;SY)(A;;GR;;;BU)");
            Assert.That(ProtectedDirectory.HasSafeAccess(readable, false, out _), Is.False);
            DirectorySecurity empty = new DirectorySecurity();
            empty.SetSecurityDescriptorSddlForm("O:SYD:P");
            Assert.That(ProtectedDirectory.HasSafeAccess(empty, true, out _), Is.False);
        }

        [Test]
        public void FinalDecisionHoldsTheFloorGate()
        {
            this.store.WithFloor(new Version(2, 1, 100, 1), floor =>
            {
                Assert.That(floor, Is.EqualTo(new Version(2, 1, 100, 1)));
                Assert.Throws<ProtectedStateBusyException>(() => this.store.Ratchet(new Version(2, 1, 900, 1)));
                return true;
            });
            Assert.That(this.store.Ratchet(new Version(1, 0, 0, 0)), Is.EqualTo(new Version(2, 1, 100, 1)));
        }

        [Test]
        public void ASharedAncestorsReadHandleCannotBlockProtectedState()
        {
            using (SafeFileHandle held = CreateFileW(
                this.parent, (uint)NativeMethods.FileAccess.FILE_LIST_DIRECTORY, (uint)FileShare.None,
                IntPtr.Zero, (uint)FileMode.Open,
                (uint)(NativeMethods.FileAttributes.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FileAttributes.FILE_FLAG_OPEN_REPARSE_POINT),
                IntPtr.Zero))
            {
                Assert.That(held.IsInvalid, Is.False);
                Assert.That(this.store.Ratchet(new Version(2, 1, 100, 1)), Is.EqualTo(new Version(2, 1, 100, 1)));
            }
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        private void Initialize()
        {
            this.store.Ratchet(new Version(2, 1, 100, 1));
        }
    }
}
