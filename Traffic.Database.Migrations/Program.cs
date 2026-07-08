using Traffic.Database.Migrations;

var connectionString = (string?)null;
for (var i = 0; i < args.Length; i++)
{
    if (args[i].StartsWith("--connection-string="))
    {
        connectionString = args[i].Split('=', 2)[1];
    }
    else if (args[i] == "--connection-string" && i + 1 < args.Length)
    {
        connectionString = args[++i];
    }
}

if (string.IsNullOrEmpty(connectionString))
{
    Console.Error.WriteLine("Usage: --connection-string=\"...\"");
    Environment.ExitCode = 1;
    return;
}

DbUpRunner.Run(connectionString);
Console.WriteLine("Migrations applied successfully.");
