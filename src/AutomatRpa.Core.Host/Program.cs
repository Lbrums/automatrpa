using System.Reflection;

namespace AutomatRpa.Core.Host;

/// <summary>Entry point. M0 skeleton: reports the product version and exits.</summary>
public static class Program
{
    /// <summary>Runs the program and returns the process exit code.</summary>
    public static int Main(string[] args)
    {
        if (args is ["--version"])
        {
            Console.WriteLine(ProductVersion());
            return 0;
        }

        Console.Error.WriteLine("usage: --version");
        return 64;
    }

    /// <summary>The informational version of this assembly.</summary>
    public static string ProductVersion() =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
}
