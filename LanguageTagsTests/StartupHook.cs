// The runtime runs this class in the app when DOTNET_STARTUP_HOOKS names this assembly.
// It finds the class by this exact name, outside any namespace.
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1050:Declare types in namespaces",
    Justification = "The runtime finds a startup hook only outside any namespace."
)]
internal static class StartupHook
{
    internal const string TriggerVariable = "LANGUAGETAGS_TEST_THROW_TRIGGER";
    internal const string Message = "Thrown by the startup hook";

    // Throws once the trigger file exists, on a thread that no catch in the app covers.
    internal static void Initialize()
    {
        string? path = Environment.GetEnvironmentVariable(TriggerVariable);
        if (path is null)
        {
            return;
        }
        Thread thread = new(() =>
        {
            while (!File.Exists(path))
            {
                Thread.Sleep(50);
            }

            // Added after the app's own handler, so it runs last and holds the abort open.
            AppDomain.CurrentDomain.UnhandledException += (_, _) => Thread.Sleep(3000);
            throw new InvalidOperationException(Message);
        })
        {
            IsBackground = true,
        };
        thread.Start();
    }
}
