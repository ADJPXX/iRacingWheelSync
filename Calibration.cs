using System.Buffers.Binary;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace iRacingWheelSync;

internal static class Calibration
{
    // UTF-32 LE begins with the UTF-16 LE signature, so check the four-byte BOMs first.
    private static readonly Encoding[] EncodingsWithPreamble =
    [
        new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true),
        new UTF8Encoding(true, true)
    ];
    private static readonly Encoding DefaultEncoding = new UTF8Encoding(false, true);

    private sealed record Entry(Guid Product, Guid Instance, YamlScalarNode InstanceNode);

    internal static MigrationPlan Plan(byte[] yaml, byte[] controls, IReadOnlyList<WheelDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentNullException.ThrowIfNull(controls);
        ArgumentNullException.ThrowIfNull(devices);

        var encoding = EncodingsWithPreamble.FirstOrDefault(e => yaml.AsSpan().StartsWith(e.Preamble)) ?? DefaultEncoding;
        var preambleLength = encoding.Preamble.Length;
        try
        {
            var text = encoding.GetString(yaml.AsSpan(preambleLength));
            var entries = ReadEntries(text);
            foreach (var device in devices)
            {
                if (device.Product == Guid.Empty)
                    continue;
                var selected = entries.FirstOrDefault(e => e.Product == device.Product);
                if (selected is null)
                    continue;
                if (device.Instance == Guid.Empty)
                    return new(SyncResult.InvalidConfiguration);

                // A binary binding contains only an instance ID. Another owner of either
                // ID makes it impossible to assign that binding to a physical device.
                if (devices.Any(d => d != device &&
                        (d.Product == device.Product || d.Instance == selected.Instance || d.Instance == device.Instance)) ||
                    entries.Any(e => !ReferenceEquals(e, selected) &&
                        (e.Product == selected.Product || e.Instance == selected.Instance || e.Instance == device.Instance)))
                    return new(SyncResult.Ambiguous);

                if (entries.Any(e => e.Product == selected.Instance || e.Product == device.Instance) ||
                    devices.Any(d => d.Product == selected.Instance || d.Product == device.Instance))
                    return new(SyncResult.Ambiguous);

                var updatedControls = UpdateControls(controls, selected.Instance, device);
                if (updatedControls is null)
                    return new(SyncResult.InconsistentControls);
                if (selected.Instance == device.Instance)
                    return new(SyncResult.Equal) { ConfiguredInstance = selected.Instance, ConnectedInstance = device.Instance };
                var updatedYaml = UpdateInstance(yaml, text, encoding, preambleLength, selected, device.Instance);
                return new(SyncResult.Updated, updatedYaml, updatedControls)
                {
                    ConfiguredInstance = selected.Instance,
                    ConnectedInstance = device.Instance
                };
            }
            return new(SyncResult.NoWheel);
        }
        catch (Exception error) when (error is DecoderFallbackException or YamlException or InvalidDataException)
        {
            return new(SyncResult.InvalidConfiguration);
        }
    }

    private static List<Entry> ReadEntries(string text)
    {
        using var reader = new StringReader(text);
        var stream = new YamlStream();
        stream.Load(new CalibrationParser(new Parser(reader)));
        if (stream.Documents.Count != 1 ||
            Field(stream.Documents[0].RootNode, "CalibrationInfo") is not YamlMappingNode calibration ||
            Field(calibration, "DeviceList") is not YamlSequenceNode list)
            throw new InvalidDataException("Expected a CalibrationInfo.DeviceList sequence.");

        var entries = new List<Entry>(list.Children.Count);
        foreach (var item in list.Children)
        {
            if (Field(item, "InstanceGUID") is not YamlScalarNode instance || !TryGuid(instance, out var id) || id == Guid.Empty)
                throw new InvalidDataException("Invalid InstanceGUID in DeviceList.");
            var productNode = Field(item, "ProductGUID");
            Guid product = Guid.Empty; // Older iRacing entries can lack ProductGUID or contain the all-zero ID.
            if (productNode is not null && (productNode is not YamlScalarNode scalar || !TryGuid(scalar, out product)))
                throw new InvalidDataException("Invalid ProductGUID in DeviceList.");
            entries.Add(new(product, id, instance));
        }
        return entries;
    }

    private static YamlNode? Field(YamlNode node, string name)
    {
        if (node is not YamlMappingNode mapping)
            throw new InvalidDataException("Expected a YAML mapping.");
        YamlNode? found = null;
        foreach (var (key, value) in mapping.Children)
        {
            if (key is not YamlScalarNode scalar || !name.Equals(scalar.Value, StringComparison.OrdinalIgnoreCase))
                continue;
            if (found is not null)
                throw new InvalidDataException($"Duplicate {name} field.");
            found = value;
        }
        return found;
    }

    private static bool TryGuid(YamlScalarNode node, out Guid guid) =>
        Guid.TryParseExact(node.Value, "B", out guid) || Guid.TryParseExact(node.Value, "D", out guid);

    // Observed iRacing GFCC v20 contains a 147-byte global section followed by
    // LRTC v8 records. Other versions have different body sizes and GUID slots.
    private static byte[]? UpdateControls(byte[] data, Guid oldInstance, WheelDevice device)
    {
        const int headerSize = 12, lrtc = headerSize + 147, records = lrtc + headerSize, bodySize = 68;
        if (data.Length < records || !data.AsSpan(0, 4).SequenceEqual("GFCC"u8) ||
            UInt32At(data, 4) != 20 || UInt32At(data, 8) != data.Length - headerSize ||
            !data.AsSpan(lrtc, 4).SequenceEqual("LRTC"u8) || UInt32At(data, lrtc + 4) != 8)
            return null;

        uint payloadSize = UInt32At(data, lrtc + 8);
        if (payloadSize > data.Length - records)
            return null;
        int end = records + (int)payloadSize;
        // Public v20 captures end at the last record or append two padding spaces.
        // Any other trailer may introduce additional bindings.
        if (end != data.Length && !data.AsSpan(end).SequenceEqual("  "u8))
            return null;

        bool found = false;
        byte[]? updated = null;
        for (int offset = records; offset < end;)
        {
            var nameAndBody = data.AsSpan(offset, end - offset);
            int nameLength = nameAndBody.IndexOf((byte)0);
            if (nameLength <= 0 || nameLength > nameAndBody.Length - 1 - bodySize ||
                nameAndBody[..nameLength].IndexOfAnyExceptInRange((byte)32, (byte)126) >= 0)
                return null;
            int body = offset + nameLength + 1;
            offset = body + bodySize;
            uint kind = UInt32At(data, body + 8);
            if (kind is 0 or 4) // Unbound or keyboard action.
                continue;
            if (kind is not (1 or 2))
                return null;
            int instanceSlot = body + (kind == 1 ? 20 : 36); // Axis and button.
            Guid instance = new(data.AsSpan(instanceSlot, 16));
            Guid product = new(data.AsSpan(instanceSlot + 16, 16));
            if (instance != oldInstance && instance != device.Instance)
            {
                // A second instance of the same product may be a stale binding or
                // a second physical unit. Neither can be silently marked current.
                if (instance != Guid.Empty && product == device.Product)
                    return null;
                continue;
            }
            if (product != Guid.Empty && product != device.Product)
                return null;
            found = true;
            if (instance == device.Instance)
                continue;
            updated ??= (byte[])data.Clone();
            device.Instance.TryWriteBytes(updated.AsSpan(instanceSlot, 16));
        }
        return found ? updated ?? data : null;
    }

    private static uint UInt32At(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));

    private static byte[] UpdateInstance(byte[] source, string text, Encoding encoding, int preambleLength,
        Entry entry, Guid newId)
    {
        int start = checked((int)entry.InstanceNode.Start.Index);
        int end = checked((int)entry.InstanceNode.End.Index);
        var scalar = text.AsSpan(start, end - start);
        // Only edit the literal GUID at this scalar's source mark. Comments, other
        // fields, quoting, newlines and all original bytes outside it stay intact.
        var relative = scalar.IndexOf(entry.Instance.ToString("D"), StringComparison.OrdinalIgnoreCase);
        if (relative < 0 || entry.InstanceNode.Style is not (ScalarStyle.Plain or ScalarStyle.DoubleQuoted or ScalarStyle.SingleQuoted))
            throw new InvalidDataException("InstanceGUID must be a literal GUID.");
        int byteOffset = preambleLength + encoding.GetByteCount(text.AsSpan(0, start + relative));
        var result = (byte[])source.Clone();
        encoding.GetBytes(newId.ToString("D").ToUpperInvariant(), result.AsSpan(byteOffset));
        return result;
    }

    // The representation model materializes child nodes recursively and resolves
    // aliases to their original source marks. Calibration files need neither aliases
    // nor deep recursion, so reject those inputs before constructing their nodes.
    private sealed class CalibrationParser(IParser parser) : IParser
    {
        private int depth;
        public ParsingEvent? Current => parser.Current;

        public bool MoveNext()
        {
            if (!parser.MoveNext())
                return false;
            if (Current is AnchorAlias || Current is NodeEvent node && (!node.Anchor.IsEmpty || !node.Tag.IsEmpty))
                throw new InvalidDataException("Unexpected YAML alias, anchor or tag.");
            if (Current is MappingStart or SequenceStart && ++depth > 64)
                throw new InvalidDataException("Calibration nesting limit exceeded.");
            if (Current is MappingEnd or SequenceEnd)
                depth--;
            return true;
        }
    }
}
