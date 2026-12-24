namespace HostTest
{
    internal static class Program
    {
        /// <summary>Exit code: how many tests failed, or below zero when they could not run.</summary>
        private static int Main(string[] arguments) => new NUnitLite.AutoRun(typeof(Program).Assembly).Execute(arguments);
    }
}
