#:package Microsoft.Diagnostics.Runtime@3.*
// Targeted analysis of the dotnet-new.IntegrationTests hang dumps (https://github.com/dotnet/sdk/issues/57241).
// usage: dotnet run analyze-hang.cs -- <dump> <dac-path>
using Microsoft.Diagnostics.Runtime;

string dumpPath = args[0];
string dacPath = args[1];

using DataTarget target = DataTarget.LoadDump(dumpPath);
ClrInfo clr = target.ClrVersions.Single();
Console.WriteLine($"Runtime {clr.Version} ({clr.Flavor}); DAC {dacPath}");
using ClrRuntime runtime = clr.CreateRuntime(dacPath, ignoreMismatch: true);
ClrHeap heap = runtime.Heap;

var managedIdToOs = runtime.Threads.ToDictionary(t => t.ManagedThreadId, t => t.OSThreadId);
string DescribeManagedThread(uint managedId) =>
    managedId == 0 ? "none" : managedIdToOs.TryGetValue((int)managedId, out uint os) ? $"managed {managedId} / OS {os}" : $"managed {managedId} (no live thread)";

string[] interestingTypes =
[
    "System.Threading.Lock",
    "System.Threading.ReaderWriterLockSlim",
    "System.Diagnostics.ProcessWaitState",
    "System.Diagnostics.Process",
];

Section("Managed threads, stacks and the synchronization/process objects each stack references");
foreach (ClrThread thread in runtime.Threads.Where(t => t.IsAlive))
{
    var frames = thread.EnumerateStackTrace().Take(80).Select(f => f.ToString()).Where(s => !string.IsNullOrEmpty(s)).ToList();
    if (frames.Count == 0)
    {
        continue;
    }

    Console.WriteLine($"## OS thread {thread.OSThreadId} (managed {thread.ManagedThreadId}){(thread.IsFinalizer ? " finalizer" : "")}");
    foreach (string? frame in frames)
    {
        Console.WriteLine($"    {frame}");
    }

    var referenced = thread.EnumerateStackRoots()
        .Select(r => r.Object)
        .Where(o => o.IsValid && o.Type?.Name is string n && interestingTypes.Contains(n))
        .DistinctBy(o => o.Address);
    foreach (ClrObject obj in referenced)
    {
        Console.WriteLine($"    -> stack references {obj.Type!.Name} 0x{obj.Address:x}: {DescribeFields(obj)}");
    }
}

Section("System.Threading.Lock instances that are held or contended");
foreach (ClrObject obj in heap.EnumerateObjects().Where(o => o.Type?.Name == "System.Threading.Lock"))
{
    uint owner = TryRead<uint>(obj, "_owningThreadId");
    uint state = TryRead<uint>(obj, "_state");
    if (owner != 0 || state != 0)
    {
        Console.WriteLine($"Lock 0x{obj.Address:x} owner={DescribeManagedThread(owner)} {DescribeFields(obj)}");
    }
}

Section("Monitor (sync block) locks that are held");
foreach (SyncBlock syncBlock in heap.EnumerateSyncBlocks().Where(s => s.IsMonitorHeld))
{
    ClrObject obj = heap.GetObject(syncBlock.Object);
    Console.WriteLine($"Monitor on {obj.Type?.Name} 0x{syncBlock.Object:x} held by thread 0x{syncBlock.HoldingThreadAddress:x}, waiters={syncBlock.WaitingThreadCount}");
}

Section("ReaderWriterLockSlim instances (Process.Start takes ProcessUtils.s_processStartLock for read; SIGCHLD handling takes it for write)");
foreach (ClrObject obj in heap.EnumerateObjects().Where(o => o.Type?.Name == "System.Threading.ReaderWriterLockSlim"))
{
    Console.WriteLine($"RWLS 0x{obj.Address:x}: writeOwner={DescribeManagedThread((uint)TryRead<int>(obj, "_writeLockOwnerId"))} {DescribeFields(obj)}");
}

foreach (ClrModule module in runtime.EnumerateModules().Where(m => m.Name?.EndsWith("System.Diagnostics.Process.dll", StringComparison.OrdinalIgnoreCase) == true))
{
    ClrType? utils = module.GetTypeByName("System.Diagnostics.ProcessUtils");
    ClrStaticField? startLock = utils?.GetStaticFieldByName("s_processStartLock");
    foreach (ClrAppDomain domain in runtime.AppDomains)
    {
        if (startLock is not null)
        {
            ClrObject value = startLock.ReadObject(domain);
            Console.WriteLine($"ProcessUtils.s_processStartLock = 0x{value.Address:x}{(value.IsValid ? $": {DescribeFields(value)}" : "")}");
        }
    }
}

Section("Child process wait states (_exited=False means the test host has not observed that child's exit)");
foreach (ClrObject obj in heap.EnumerateObjects().Where(o => o.Type?.Name == "System.Diagnostics.ProcessWaitState"))
{
    Console.WriteLine($"ProcessWaitState 0x{obj.Address:x}: {DescribeFields(obj)}");
}

Section("Process objects");
foreach (ClrObject obj in heap.EnumerateObjects().Where(o => o.Type?.Name == "System.Diagnostics.Process"))
{
    Console.WriteLine($"Process 0x{obj.Address:x}: {DescribeFields(obj)}");
}

static void Section(string title) => Console.WriteLine($"{Environment.NewLine}==================== {title}");

static T TryRead<T>(ClrObject obj, string field) where T : unmanaged
{
    try
    {
        return obj.Type?.GetFieldByName(field) is null ? default : obj.ReadField<T>(field);
    }
    catch (Exception)
    {
        return default;
    }
}

static string DescribeFields(ClrObject obj)
{
    var parts = new List<string>();
    foreach (ClrInstanceField field in obj.Type!.Fields)
    {
        string? name = field.Name;
        if (name is null)
        {
            continue;
        }

        try
        {
            string? value = field.ElementType switch
            {
                ClrElementType.Boolean => obj.ReadField<bool>(name).ToString(),
                ClrElementType.Int8 => obj.ReadField<sbyte>(name).ToString(),
                ClrElementType.UInt8 => obj.ReadField<byte>(name).ToString(),
                ClrElementType.Int16 => obj.ReadField<short>(name).ToString(),
                ClrElementType.UInt16 => obj.ReadField<ushort>(name).ToString(),
                ClrElementType.Int32 => obj.ReadField<int>(name).ToString(),
                ClrElementType.UInt32 => obj.ReadField<uint>(name).ToString(),
                ClrElementType.Int64 => obj.ReadField<long>(name).ToString(),
                ClrElementType.UInt64 => obj.ReadField<ulong>(name).ToString(),
                ClrElementType.Class or ClrElementType.Object or ClrElementType.String => DescribeReference(obj.ReadObjectField(name)),
                _ => null,
            };

            if (value is not null)
            {
                parts.Add($"{name}={value}");
            }
        }
        catch (Exception)
        {
        }
    }

    return string.Join(", ", parts);
}

static string DescribeReference(ClrObject value)
{
    if (value.IsNull)
    {
        return "null";
    }

    if (value.Type?.IsString == true)
    {
        return $"\"{value.AsString(maxLength: 200)}\"";
    }

    return $"{value.Type?.Name}@0x{value.Address:x}";
}
