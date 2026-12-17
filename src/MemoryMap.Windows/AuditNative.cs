using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace MemoryMap.Windows;

public sealed record PoolEntry(string Tag, string Pool, uint Allocs, uint Frees, long Bytes);

[SupportedOSPlatform("windows")]
public static unsafe class AuditNative
{
    // SYSTEM_BOOT_ENVIRONMENT_INFORMATION starts with BootIdentifier.
    public static string Boot()
    {
        byte* data = stackalloc byte[64];
        if (Native.NtQuerySystemInformation(90, data, 64, out var length) != 0 || length < 16 || *(Guid*)data == Guid.Empty)
        {
            throw new InvalidOperationException("Windows boot identifier unavailable");
        }
        return (*(Guid*)data).ToString("N");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TagInfo
    {
        public uint Code, Paged, PagedFree;
        public long PagedBytes;
        public uint Nonpaged, NonpagedFree;
        public long NonpagedBytes;
    }

    public static List<PoolEntry> Pools()
    {
        var size = 262144u;
        while (size <= 16777216)
        {
            var data = new byte[size];
            fixed (byte* p = data)
            {
                var status = Native.NtQuerySystemInformation(22, p, size, out var needed);
                if (status == Native.StatusInfoLengthMismatch)
                {
                    size = checked(needed + 65536);
                    continue;
                }
                if (status != 0 || needed < 8 || needed > size || *(uint*)p > (needed - 8) / sizeof(TagInfo))
                {
                    throw new InvalidOperationException($"Pool tags unavailable (0x{status:X8})");
                }
                var list = new List<PoolEntry>();
                var rows = (TagInfo*)(p + 8);
                for (var i = 0; i < *(uint*)p; i++)
                {
                    var r = rows[i];
                    string tag = Encoding.Latin1.GetString((byte*)&r.Code, 4);
                    if (tag.Any(char.IsControl))
                    {
                        tag = $"0x{r.Code:X8}";
                    }
                    if (r.Paged != 0 || r.PagedBytes != 0)
                    {
                        list.Add(new(tag, "Paged", r.Paged, r.PagedFree, r.PagedBytes));
                    }
                    if (r.Nonpaged != 0 || r.NonpagedBytes != 0)
                    {
                        list.Add(new(tag, "Nonpaged", r.Nonpaged, r.NonpagedFree, r.NonpagedBytes));
                    }
                }
                return list;
            }
        }
        throw new InvalidOperationException("Pool tag buffer limit");
    }
}
