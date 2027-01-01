// Reads one completed WindowsVerification .nettrace offline. See README.md for the report.
try
{
    if (args is ["--self-test"]) return SelfTest.Run();
    if (args is not [var input, var report])
    {
        Console.Error.WriteLine("Usage: dotnet TraceStacks.dll <input.nettrace> <new-report.json> | --self-test");
        return 2;
    }
    TraceFile.Create(input, report);
    Console.WriteLine("Report written.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"TraceStacks: {error.Message}");
    return 1;
}
