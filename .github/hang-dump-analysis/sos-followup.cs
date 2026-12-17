// Turns SOS output into follow-up dotnet-dump commands for the dotnet-new hang dumps
// (https://github.com/dotnet/sdk/issues/57241). Prints one command per line.
//   dotnet run sos-followup.cs -- threads <clrstack -all + syncblk output>
//   dotnet run sos-followup.cs -- objects <previous follow-up output>
using System.Text.RegularExpressions;

var blockedFrame = new Regex(
    @"Lock\.TryEnterSlow|(?<!LowLevel)Monitor\.(Enter|SynchronizedMethodEnter)|Command\.ExecuteCore|WaitForExit|" +
    @"ProcessWaitState|SafeProcessHandle|Process\.Start|StreamWriter|ConsoleStream|Interop\+Sys\.Write");
var interestingType = new Regex(
    @"SyncTextWriter|StreamWriter|ConsoleRouter|ConsoleStream|System\.Threading\.Lock$|ReaderWriterLockSlim|Terminal|" +
    @"AnsiConsole|Reporter|ConsoleLogger|TextWriter|ProcessWaitState|System\.Diagnostics\.Process$|SafeProcessHandle|" +
    @"StreamForwarder|SafeFileHandle");

string text = File.ReadAllText(args[1]);
var commands = new List<string>();

if (args[0] == "threads")
{
    foreach (string block in Regex.Split(text, @"(?m)^(?=OS Thread Id: )"))
    {
        Match id = Regex.Match(block, @"^OS Thread Id: 0x([0-9a-fA-F]+)");
        if (id.Success && blockedFrame.IsMatch(block))
        {
            commands.AddRange([$"setthread --tid {Convert.ToInt32(id.Groups[1].Value, 16)}", "clrstack -a", "dso"]);
        }
    }

    // syncblk rows: Index SyncBlock MonitorHeld Recursion OwningThread OSId ThreadId Object Type
    foreach (Match row in Regex.Matches(text, @"(?m)^\s*\d+\s+[0-9A-Fa-f]+\s+\d+\s+\d+\s+[0-9A-Fa-f]+\s+([0-9a-f]+)\s+\d+\s+([0-9a-fA-F]{8,16})\s+(\S+)"))
    {
        commands.AddRange([$"dumpobj {row.Groups[2].Value}", $"setthread --tid {Convert.ToInt32(row.Groups[1].Value, 16)}", "clrstack -a", "dso"]);
    }

    commands.AddRange(["dumpheap -stat -type System.Diagnostics.ProcessWaitState", "dumpheap -short -type System.Diagnostics.ProcessWaitState"]);
}
else
{
    var addresses = new List<string>();

    // dso rows: "SP/REG Object Name"
    foreach (Match row in Regex.Matches(text, @"(?m)^\s*\w+\s+([0-9a-f]{12,16})\s+(\S+)\s*$"))
    {
        if (interestingType.IsMatch(row.Groups[2].Value))
        {
            addresses.Add(row.Groups[1].Value);
        }
    }

    // dumpobj rows: "MT Field Offset Type VT Attr Value Name"
    foreach (Match row in Regex.Matches(text, @"(?m)^\s*[0-9a-f]+\s+[0-9a-f]+\s+[0-9a-f]+\s+(\S+)\s+\d+\s+instance\s+([0-9a-f]{12,16})\s+(\w+)"))
    {
        if (interestingType.IsMatch(row.Groups[1].Value) || row.Groups[3].Value is "_lock" or "_out" or "_writer" or "_stream" or "_inner" or "_innerWriter")
        {
            addresses.Add(row.Groups[2].Value);
        }
    }

    // dumpheap -short rows
    foreach (Match row in Regex.Matches(text, @"(?m)^([0-9a-f]{12,16})\s*$"))
    {
        addresses.Add(row.Groups[1].Value);
    }

    foreach (string address in addresses.Distinct().Where(a => Convert.ToUInt64(a, 16) != 0))
    {
        commands.Add($"dumpobj {address}");
    }
}

foreach (string command in commands)
{
    Console.WriteLine(command);
}
