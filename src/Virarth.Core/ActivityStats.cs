using System.IO.MemoryMappedFiles;

namespace Virarth;

/// <summary>Shared-folder byte counters for the GUI's device bar: virarthctl writes them into named shared memory,
/// the GUI reads them.</summary>
public static class ActivityStats
{
    public const int ShareRx = 0, ShareTx = 1;
    const int Slots = 8;

    static MemoryMappedFile? _file;
    static MemoryMappedViewAccessor? _view;
    static readonly object Lock = new();

    static string MapName(string vm) => $"virarth-activity-{vm.ToLowerInvariant()}";

    public static void Open(string vm)
    {
        try
        {
            _file = MemoryMappedFile.CreateOrOpen(MapName(vm), Slots * 8);
            _view = _file.CreateViewAccessor(0, Slots * 8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static void Add(int slot, long bytes)
    {
        if (_view is null || bytes <= 0) return;
        lock (Lock) _view.Write(slot * 8, _view.ReadInt64(slot * 8) + bytes);
    }

    /// <summary>Reader side: null when the VM's virarthctl isn't running.</summary>
    public static long[]? Read(string vm)
    {
        try
        {
            using var file = MemoryMappedFile.OpenExisting(MapName(vm), MemoryMappedFileRights.Read);
            using var view = file.CreateViewAccessor(0, Slots * 8, MemoryMappedFileAccess.Read);
            var values = new long[Slots];
            view.ReadArray(0, values, 0, Slots);
            return values;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FileNotFoundException) { return null; }
    }
}
