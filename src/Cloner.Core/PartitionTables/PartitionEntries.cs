using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using Cloner.Core.Cloning;
using Cloner.Core.Layout;

namespace Cloner.Core.PartitionTables;

/// <summary>Una entrada de la tabla principal: una entrada GPT o una de las cuatro primarias del MBR.</summary>
/// <param name="Slot">Posición de la entrada en la matriz GPT o en el MBR (0–3).</param>
/// <param name="GptType">Tipo GPT; nulo en MBR.</param>
/// <param name="Unique">Identificador único GPT; nulo en MBR.</param>
/// <param name="Attributes">Atributos GPT; 0 en MBR.</param>
/// <param name="Name">Nombre GPT; vacío en MBR.</param>
/// <param name="MbrType">Byte de tipo MBR; 0 en GPT.</param>
internal sealed record TableEntry(int Slot, long Offset, long Size, Guid? GptType, Guid? Unique, ulong Attributes, string Name, byte MbrType);

/// <summary>
/// Bytes de una tabla modificada, listos para escribir: el principio del disco (MBR, o MBR protector,
/// cabecera GPT y entradas) y, en GPT, la copia de respaldo (entradas y cabecera) en su posición.
/// </summary>
internal sealed record TableImage(byte[] Head, long BackupOffset, byte[]? Backup);

/// <summary>
/// Lee y cambia entradas sueltas de una tabla de particiones que se conserva: añadir la partición
/// donde va la copia de otra (RF-15), cambiar su tipo o quitarla. Las demás entradas no se tocan.
/// No toca discos.
/// </summary>
internal static class PartitionEntries
{
    private const int MbrEntries = 446;
    private const int MbrEntrySize = 16;
    private const int GptNameChars = 36;

    /// <summary>Entradas en uso de la tabla principal. Las lógicas de MBR (en la cadena de EBR) no están.</summary>
    public static IReadOnlyList<TableEntry> Read(ReadOnlySpan<byte> head, PartitionTableInfo table, int sectorSize)
    {
        ArgumentNullException.ThrowIfNull(table);
        var entries = new List<TableEntry>();
        if (table.Style == Inventory.PartitionStyle.Mbr)
        {
            for (var i = 0; i < 4; i++)
            {
                var entry = head.Slice(MbrEntries + (i * MbrEntrySize), MbrEntrySize);
                if (entry[4] == 0)
                {
                    continue;
                }

                var start = (long)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]) * sectorSize;
                var size = (long)BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]) * sectorSize;
                entries.Add(new TableEntry(i, start, size, null, null, 0, string.Empty, entry[4]));
            }

            return entries;
        }

        if (table.Gpt is not { } gpt)
        {
            return entries;
        }

        var array = head.Slice((int)(gpt.PartitionEntryLba * sectorSize), gpt.EntriesSectors * sectorSize);
        for (var i = 0; i < gpt.EntryCount; i++)
        {
            var entry = array.Slice(i * (int)gpt.EntrySize, (int)gpt.EntrySize);
            if (entry[..16].IndexOfAnyExcept((byte)0) < 0)
            {
                continue;
            }

            var first = BinaryPrimitives.ReadInt64LittleEndian(entry[32..]);
            var last = BinaryPrimitives.ReadInt64LittleEndian(entry[40..]);
            var name = Encoding.Unicode.GetString(entry.Slice(56, GptNameChars * 2)).TrimEnd('\0');
            entries.Add(new TableEntry(
                i,
                first * sectorSize,
                (last - first + 1) * sectorSize,
                new Guid(entry[..16]),
                new Guid(entry.Slice(16, 16)),
                BinaryPrimitives.ReadUInt64LittleEndian(entry[48..]),
                name,
                0));
        }

        return entries;
    }

    /// <summary>Hay una entrada libre en la tabla para una partición nueva (en MBR, solo primarias).</summary>
    public static bool HasFreeSlot(ReadOnlySpan<byte> head, PartitionTableInfo table, int sectorSize)
    {
        ArgumentNullException.ThrowIfNull(table);
        var used = Read(head, table, sectorSize).Count;
        return table.Style switch
        {
            Inventory.PartitionStyle.Mbr => used < 4,
            Inventory.PartitionStyle.Gpt => table.Gpt is { } gpt && gpt.EntrySize >= StyleConversion.GptEntrySize && used < gpt.EntryCount,
            _ => false,
        };
    }

    /// <summary>
    /// Añade una partición en la primera entrada libre. En GPT, con <paramref name="noDriveLetter"/>
    /// Windows no le da letra de unidad (mientras se prepara, para que no ofrezca formatearla).
    /// </summary>
    public static TableImage Add(ReadOnlySpan<byte> head, PartitionTableInfo table, int sectorSize, long offset, long size, ConvertedType type, Guid unique, bool noDriveLetter)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(type);
        var image = Copy(head, table, sectorSize);
        if (offset % sectorSize != 0 || size % sectorSize != 0 || size <= 0)
        {
            throw new ArgumentException("La partición debe empezar y terminar en un límite de sector.");
        }

        if (table.Style == Inventory.PartitionStyle.Mbr)
        {
            var slot = Enumerable.Range(0, 4).FirstOrDefault(i => image[MbrEntries + (i * MbrEntrySize) + 4] == 0, -1);
            if (slot < 0)
            {
                throw new CloneException("La tabla MBR del destino ya tiene sus cuatro particiones primarias.");
            }

            WriteMbrEntry(image.AsSpan(MbrEntries + (slot * MbrEntrySize), MbrEntrySize), offset, size, type.MbrType, sectorSize);
            return new TableImage(image, 0, null);
        }

        var gpt = table.Gpt ?? throw new CloneException("La tabla del destino no es MBR ni GPT.");
        var entries = Entries(image, gpt, sectorSize);
        var free = -1;
        for (var i = 0; i < gpt.EntryCount && free < 0; i++)
        {
            if (entries.Slice(i * (int)gpt.EntrySize, 16).IndexOfAnyExcept((byte)0) < 0)
            {
                free = i;
            }
        }

        if (free < 0 || gpt.EntrySize < StyleConversion.GptEntrySize)
        {
            throw new CloneException("La tabla GPT del destino no tiene entradas libres.");
        }

        var first = offset / sectorSize;
        var last = ((offset + size) / sectorSize) - 1;
        if (first < gpt.FirstUsableLba || last > gpt.LastUsableLba)
        {
            throw new CloneException("La partición nueva queda fuera del espacio utilizable de la tabla GPT del destino.");
        }

        var entry = entries.Slice(free * (int)gpt.EntrySize, (int)gpt.EntrySize);
        entry.Clear();
        type.GptType.TryWriteBytes(entry);
        unique.TryWriteBytes(entry[16..]);
        BinaryPrimitives.WriteInt64LittleEndian(entry[32..], first);
        BinaryPrimitives.WriteInt64LittleEndian(entry[40..], last);
        BinaryPrimitives.WriteUInt64LittleEndian(entry[48..], type.GptAttributes | (noDriveLetter ? TableBuilder.NoDriveLetterAttribute : 0));
        WriteName(entry, type.GptName);
        return Seal(image, gpt, sectorSize);
    }

    /// <summary>
    /// Cambia el tipo (y en GPT los atributos y el nombre) de la entrada de la partición que empieza
    /// en <paramref name="offset"/>. Conserva su posición, su tamaño y su identificador único.
    /// </summary>
    public static TableImage SetType(ReadOnlySpan<byte> head, PartitionTableInfo table, int sectorSize, long offset, ConvertedType type)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(type);
        var image = Copy(head, table, sectorSize);
        var current = Read(image, table, sectorSize).FirstOrDefault(e => e.Offset == offset)
            ?? throw new CloneException("La tabla del destino no tiene una entrada para esa partición.");

        if (table.Style == Inventory.PartitionStyle.Mbr)
        {
            image[MbrEntries + (current.Slot * MbrEntrySize) + 4] = type.MbrType;
            return new TableImage(image, 0, null);
        }

        var gpt = table.Gpt!;
        var entry = Entries(image, gpt, sectorSize).Slice(current.Slot * (int)gpt.EntrySize, (int)gpt.EntrySize);
        type.GptType.TryWriteBytes(entry);
        BinaryPrimitives.WriteUInt64LittleEndian(entry[48..], type.GptAttributes);
        entry.Slice(56, GptNameChars * 2).Clear();
        WriteName(entry, type.GptName);
        return Seal(image, gpt, sectorSize);
    }

    /// <summary>Quita la entrada de la partición que empieza en <paramref name="offset"/>.</summary>
    public static TableImage Remove(ReadOnlySpan<byte> head, PartitionTableInfo table, int sectorSize, long offset)
    {
        ArgumentNullException.ThrowIfNull(table);
        var image = Copy(head, table, sectorSize);
        var current = Read(image, table, sectorSize).FirstOrDefault(e => e.Offset == offset)
            ?? throw new CloneException("La tabla del destino no tiene una entrada para esa partición.");
        if (table.Style == Inventory.PartitionStyle.Mbr)
        {
            image.AsSpan(MbrEntries + (current.Slot * MbrEntrySize), MbrEntrySize).Clear();
            return new TableImage(image, 0, null);
        }

        var gpt = table.Gpt!;
        Entries(image, gpt, sectorSize).Slice(current.Slot * (int)gpt.EntrySize, (int)gpt.EntrySize).Clear();
        return Seal(image, gpt, sectorSize);
    }

    /// <summary>Bytes que ocupa la tabla al principio del disco.</summary>
    public static int Length(PartitionTableInfo table, int sectorSize) => PartitionTable.TableBytes(table, sectorSize);

    private static byte[] Copy(ReadOnlySpan<byte> head, PartitionTableInfo table, int sectorSize)
    {
        if (table.Style == Inventory.PartitionStyle.Raw || table.Defect is not null)
        {
            throw new CloneException("La tabla de particiones del destino no es válida.");
        }

        var length = Length(table, sectorSize);
        if (head.Length < length)
        {
            throw new ArgumentException("Faltan bytes de la tabla de particiones.", nameof(head));
        }

        return head[..length].ToArray();
    }

    private static Span<byte> Entries(byte[] image, GptHeader gpt, int sectorSize) =>
        image.AsSpan((int)(gpt.PartitionEntryLba * sectorSize), gpt.EntriesSectors * sectorSize);

    /// <summary>Recalcula los CRC de la cabecera principal y genera la copia de respaldo con las mismas entradas.</summary>
    private static TableImage Seal(byte[] image, GptHeader gpt, int sectorSize)
    {
        var entries = Entries(image, gpt, sectorSize);
        var header = gpt with { EntriesCrc = Crc32.HashToUInt32(entries[..(int)gpt.EntriesBytes]) };
        header.Encode(gpt.MyLba, gpt.AlternateLba, gpt.LastUsableLba, gpt.PartitionEntryLba).CopyTo(image, sectorSize);

        var backupEntriesLba = gpt.AlternateLba - gpt.EntriesSectors;
        var backup = new byte[entries.Length + sectorSize];
        entries.CopyTo(backup);
        header.Encode(gpt.AlternateLba, gpt.MyLba, gpt.LastUsableLba, backupEntriesLba).CopyTo(backup, entries.Length);
        return new TableImage(image, backupEntriesLba * sectorSize, backup);
    }

    private static void WriteMbrEntry(Span<byte> entry, long offset, long size, byte type, int sectorSize)
    {
        var start = offset / sectorSize;
        var count = size / sectorSize;
        if (start + count > uint.MaxValue)
        {
            throw new CloneException("Con tabla MBR, una partición no puede pasar de los primeros 2 TB del disco.");
        }

        entry.Clear();
        entry[0] = 0x00;

        // Direcciones CHS fuera de rango: los sistemas actuales usan las LBA.
        entry[1] = entry[5] = 0xFE;
        entry[2] = entry[3] = entry[6] = entry[7] = 0xFF;
        entry[4] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], (uint)start);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], (uint)count);
    }

    private static void WriteName(Span<byte> entry, string name)
    {
        var text = name.Length > GptNameChars ? name[..GptNameChars] : name;
        Encoding.Unicode.GetBytes(text).CopyTo(entry[56..]);
    }
}
