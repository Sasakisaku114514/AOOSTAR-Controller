using System.Buffers.Binary;
using AOOSTAR.Application.Protocol;

namespace AOOSTAR.Infrastructure.Storage;

public static class SmartAttributes
{
    // NVME_HEALTH_INFO_LOG. Use the byte offset as ID, not a fabricated ATA attribute.
    public static SmartAttributeDto[] Nvme(ReadOnlySpan<byte> page)
    {
        if (page.Length != 512 || page.IndexOfAnyExcept((byte)0) < 0 || page.IndexOfAnyExcept((byte)255) < 0)
            return [];
        List<SmartAttributeDto> rows = [];
        void Add(int offset, string key, long value) => rows.Add(new($"+{offset:X3}", key, value));
        Add(0, "WarningBits", page[0]);
        if (page[3] <= 100) Add(3, "Spare", page[3]);
        if (page[4] <= 100) Add(4, "SpareLimit", page[4]);
        Add(5, "Used", page[5]);
        string[] counters = ["UnitsRead", "UnitsWritten", "ReadCommands", "WriteCommands",
            "BusyMinutes", "PowerCycles", "PowerHours", "UnsafeShutdowns", "MediaErrors", "ErrorEntries"];
        for (int i = 0; i < counters.Length; i++)
        {
            int offset = 32 + i * 16;
            var raw = BinaryPrimitives.ReadUInt128LittleEndian(page[offset..]);
            if (raw <= long.MaxValue) Add(offset, counters[i], (long)raw);
        }
        Add(192, "WarmMinutes", BinaryPrimitives.ReadUInt32LittleEndian(page[192..]));
        Add(196, "HotMinutes", BinaryPrimitives.ReadUInt32LittleEndian(page[196..]));
        for (int offset = 200; offset < 216; offset += 2)
        {
            int kelvin = BinaryPrimitives.ReadUInt16LittleEndian(page[offset..]);
            if (kelvin is > 200 and < 500) Add(offset, "Sensor", kelvin - 273);
        }
        return rows.ToArray();
    }

    // STORAGE_PREDICT_FAILURE.VendorSpecific may contain a SMART READ DATA sector.
    // Do not interpret vendor-specific raw units (e.g. SSD LBAs or power-on time).
    public static SmartAttributeDto[] Ata(ReadOnlySpan<byte> page)
    {
        if (page.Length != 512 || BinaryPrimitives.ReadUInt16LittleEndian(page) is 0 or 65535) return [];
        int sum = 0;
        foreach (byte b in page) sum += b;
        if ((sum & 255) != 0) return [];
        List<SmartAttributeDto> rows = [];
        for (int offset = 2; offset < 362; offset += 12)
        {
            int id = page[offset];
            if (id is 0 or 255) continue;
            string key = id switch {
                5 => "Reallocated", 9 => "PowerRaw", 12 => "PowerCycles", 194 => "TempRaw",
                197 => "PendingSectors", 198 => "Uncorrectable", 199 => "CrcErrors", _ => "AtaRaw"
            };
            long raw = 0;
            for (int i = 5; i >= 0; --i) raw = (raw << 8) | page[offset + 5 + i];
            rows.Add(new($"{id:X2}", key, raw));
        }
        return rows.ToArray();
    }
}
