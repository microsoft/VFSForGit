using NUnitLite;

namespace GVFS.CommandLine.Tests
{
    public class Program
    {
        public static int Main(string[] args)
        {
            if (args.Length == 4 && args[0] == FatalMountTelemetryTests.ExitProbeArgument)
            {
                return FatalMountTelemetryTests.RunExitProbe(args[1], bool.Parse(args[2]), bool.Parse(args[3]));
            }

            if (args.Length == 4 && args[0] == MountPipeShutdownTests.MidReplyProbeArgument)
            {
                return MountPipeShutdownTests.RunMidReplyProbe(args[1], args[2], bool.Parse(args[3]));
            }

            return new AutoRun().Execute(args);
        }
    }
}
