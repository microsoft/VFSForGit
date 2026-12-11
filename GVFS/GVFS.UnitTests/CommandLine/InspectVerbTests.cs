using GVFS.Common;
using NUnit.Framework;
using System;
using System.Linq;

namespace GVFS.UnitTests.CommandLine
{
    [TestFixture]
    public class InspectVerbTests
    {
        [TestCase("inspect path file.txt --json", false)]
        [TestCase("inspect path file.txt --output evidence", false)]
        [TestCase("inspect path", true)]
        [TestCase("inspect path file.txt --repair", true)]
        [TestCase("diagnose file", false)]
        public void NestedSyntaxDoesNotChangeLegacyDiagnoseParsing(string arguments, bool hasErrors)
        {
            System.CommandLine.ParseResult result = GVFS.Program.BuildRootCommand().Parse(arguments.Split(' '));
            Assert.That(result.Errors.Any(), Is.EqualTo(hasErrors));
        }

        [TestCase]
        public void RelativePathUsesTheWorkingTreeWithoutAFileExistenceProbe()
        {
            Assert.That(InspectionPaths.RelativeToWorkingTree(@"C:\repo\src\missing\file.txt", @"C:\repo\src"), Is.EqualTo("missing/file.txt"));
            Assert.That(InspectionPaths.Ancestors("folder/file.txt"), Is.EqualTo(new[] { "folder/file.txt", "folder" }));
        }

        [TestCase]
        [Category("ExceptionExpected")]
        public void RejectsPathsOutsideTheWorkingTree()
        {
            Assert.Throws<ArgumentException>(() => InspectionPaths.RelativeToWorkingTree(@"C:\repo\src-other\file.txt", @"C:\repo\src"));
        }
    }
}
