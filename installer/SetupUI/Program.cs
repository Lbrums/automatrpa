namespace AutomatRpa.Setup
{
    using WixToolset.BootstrapperApplicationApi;

    /// <summary>The process Burn starts for the setup interface (ADR-014).</summary>
    internal static class Program
    {
        private static int Main()
        {
            ManagedBootstrapperApplication.Run(new SetupApplication());
            return 0;
        }
    }
}
