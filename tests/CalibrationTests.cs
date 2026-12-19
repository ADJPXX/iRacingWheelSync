using System.Buffers.Binary;
using System.Text;
using Xunit;

namespace iRacingWheelSync.Tests;

public sealed class CalibrationTests
{
    private static readonly Guid Product = Guid.Parse("0E506543-0000-0000-0000-504944564944");
    private static readonly Guid OtherProduct = Guid.Parse("12476543-0000-0000-0000-504944564944");
    private static readonly Guid Old = Guid.Parse("A1234550-A27A-11E0-A054-ABCDEF0000FF");
    private static readonly Guid Current = Guid.Parse("B321BA50-B27A-11E0-B054-ABCDEF0000EE");
    private static readonly Guid OtherInstance = Guid.Parse("C3234550-C27A-11E0-C054-ABCDEF0000DC");
    private static readonly WheelDevice Wheel = new(Product, Current);

    private static string Header => "---\nCalibrationInfo:\n  DeviceList:\n";
    private static string Record(Guid product, Guid instance) =>
        $"  - DeviceName: 'Controle'\n    InstanceGUID: '{instance:B}'\n    ProductGUID: '{product:B}'\n";
    private static string Profile => Header + Record(Product, Old);
    private static MigrationPlan Plan(string text, byte[]? controls = null, params WheelDevice[] devices) =>
        Calibration.Plan(Encoding.UTF8.GetBytes(text), controls ?? ControlsFixture.Axis(Product, Old), devices.Length == 0 ? [Wheel] : devices);

    [Fact]
    public void ReorderedKeysAndNestedDecoysUpdateOnlyTheSelectedInstance()
    {
        var text = Header +
            $"  - DeviceName: 'Volante 🏁 {Old:B}' # {Old:B}\n    ProductGUID: \"{Product:B}\"\n" +
            $"    AxisList:\n    - Axis: 0\n      InstanceGUID: '{OtherInstance:B}'\n" +
            $"    InstanceGUID: \"{Old:B}\" # manter {Old:B}\n" +
            Record(OtherProduct, OtherInstance) + $"Note: '{Old:B}'\n";
        var result = Plan(text);
        Assert.Equal(SyncResult.Updated, result.Result);
        Assert.Equal(text.Replace($"InstanceGUID: \"{Old:B}\"", $"InstanceGUID: \"{Current.ToString("B").ToUpperInvariant()}\""),
            Encoding.UTF8.GetString(result.Yaml!));
        Assert.Equal(ControlsFixture.Axis(Product, Current), result.Controls);
    }

    [Fact]
    public void NeverPairsInstanceFromOneDeviceWithProductFromAnother()
    {
        var text = Header + $"  - InstanceGUID: '{Old:B}'\n  - ProductGUID: '{Product:B}'\n";
        var result = Plan(text);
        Assert.Equal(SyncResult.InvalidConfiguration, result.Result);
        Assert.Null(result.Yaml);
        Assert.Null(result.Controls);
    }

    [Fact]
    public void CommentsAndUnrelatedMappingsCannotSelectAnAttachedDevice()
    {
        var text = Header + Record(OtherProduct, OtherInstance) +
            $"# ProductGUID: '{Product:B}'\nOther:\n  ProductGUID: '{Product:B}'\n  InstanceGUID: '{Old:B}'\n";
        Assert.Equal(SyncResult.NoWheel, Plan(text).Result);
    }

    [Fact]
    public void LegacyRecordsWithoutUsableProductIdsPreserveOtherCalibrations()
    {
        var prefix = Header + $"  - InstanceGUID: '{OtherInstance:B}'\n" +
            Record(Guid.Empty, Guid.Parse("11111111-2222-3333-4444-555555555555"));
        var result = Plan(prefix + Record(Product, Old));
        Assert.Equal(SyncResult.Updated, result.Result);
        Assert.StartsWith(prefix, Encoding.UTF8.GetString(result.Yaml!));
    }

    [Fact]
    public void FirstConfiguredAttachedDeviceRetainsPriorityAmongDistinctPeripherals()
    {
        var text = Header + Record(OtherProduct, OtherInstance) + Record(Product, Old);
        var pedal = new WheelDevice(OtherProduct, OtherInstance);
        var controls = ControlsFixture.Build(("Brake", 1, OtherInstance, OtherProduct, Guid.Empty),
            ("Steer", 1, Old, Product, Guid.Empty));
        Assert.Equal(SyncResult.Equal, Plan(text, controls, pedal, Wheel).Result);
        Assert.Equal(SyncResult.Updated, Plan(text, controls, Wheel, pedal).Result);
    }

    [Fact]
    public void TwoConnectedInstancesOfTheSameProductAreAmbiguousInEitherOrder()
    {
        var second = new WheelDevice(Product, OtherInstance);
        Assert.Equal(SyncResult.Ambiguous, Plan(Profile, null, Wheel, second).Result);
        Assert.Equal(SyncResult.Ambiguous, Plan(Profile, null, second, Wheel).Result);
    }

    [Fact]
    public void DuplicateProductOrConflictingInstanceOwnersLeaveBothFilesUntouched()
    {
        foreach (var record in new[] { Record(Product, OtherInstance), Record(OtherProduct, Old), Record(OtherProduct, Current),
                                       Record(Old, OtherInstance) })
        {
            var result = Plan(Profile + record);
            Assert.Equal(SyncResult.Ambiguous, result.Result);
            Assert.Null(result.Yaml);
            Assert.Null(result.Controls);
        }
        Assert.Equal(SyncResult.Ambiguous, Plan(Profile, null, Wheel, new(OtherProduct, Old)).Result);
    }

    [Fact]
    public void UpdatesEachAxisAndButtonSlotPreservingMetadataAndUnrelatedBytes()
    {
        byte[] Build(Guid target)
        {
            var bytes = ControlsFixture.Build(("Steer", 1, target, Product, Old), ("Shift", 2, Old, target, Product),
                ("Radio", 2, Guid.Empty, Current, Product), ("Key", 4, Old, Guid.Empty, Guid.Empty),
                ("Brake", 1, OtherInstance, OtherProduct, Guid.Empty));
            Old.TryWriteBytes(bytes.AsSpan(30, 16)); // Global configuration, outside the binding records.
            return bytes;
        }
        var controls = Build(Old);
        var expected = Build(Current);
        var original = (byte[])controls.Clone();
        var result = Plan(Profile, controls);
        Assert.Equal(SyncResult.Updated, result.Result);
        Assert.Equal(expected, result.Controls);
        Assert.Equal(original, controls);
        Assert.Equal(SyncResult.Equal, Calibration.Plan(result.Yaml!, result.Controls!, [Wheel]).Result);
    }

    [Fact]
    public void AlreadyMigratedBinaryCanFinishAnOlderInterruptedMigration()
    {
        var controls = ControlsFixture.Axis(Product, Current);
        var result = Plan(Profile, controls);
        Assert.Equal(SyncResult.Updated, result.Result);
        Assert.Equal(controls, result.Controls);
        Assert.Equal(SyncResult.Equal, Calibration.Plan(result.Yaml!, result.Controls!, [Wheel]).Result);
    }

    [Fact]
    public void MissingBinaryReferenceNeverReportsSuccessEvenWhenYamlAlreadyMatches()
    {
        foreach (var instance in new[] { Old, Current })
        foreach (var controls in new[] { Array.Empty<byte>(), ControlsFixture.Axis(OtherProduct, OtherInstance), Current.ToByteArray()[..15] })
        {
            var result = Plan(Header + Record(Product, instance), controls);
            Assert.Equal(SyncResult.InconsistentControls, result.Result);
            Assert.Null(result.Yaml);
            Assert.Null(result.Controls);
        }
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf8-bom")]
    [InlineData("utf16-le")]
    [InlineData("utf16-be")]
    [InlineData("utf32-le")]
    [InlineData("utf32-be")]
    public void PreservesEncodingPreambleLineEndingsAndUnrelatedText(string format)
    {
        Encoding encoding = format switch
        {
            "utf8" => new UTF8Encoding(false),
            "utf8-bom" => new UTF8Encoding(true),
            "utf16-le" => new UnicodeEncoding(false, true),
            "utf16-be" => new UnicodeEncoding(true, true),
            "utf32-le" => new UTF32Encoding(false, true),
            "utf32-be" => new UTF32Encoding(true, true),
            _ => throw new ArgumentException(nameof(format))
        };
        var text = ("# direção 🏁\n" + Profile).Replace("\n", "\r\n");
        byte[] Encode(string s) => [.. encoding.GetPreamble(), .. encoding.GetBytes(s)];
        var bytes = Encode(text);
        var result = Calibration.Plan(bytes, ControlsFixture.Axis(Product, Old), [Wheel]);
        Assert.Equal(SyncResult.Updated, result.Result);
        Assert.Equal(Encode(text.Replace(Old.ToString("D"), Current.ToString("D").ToUpperInvariant())), result.Yaml);
        Assert.Equal(Encode(text), bytes);
    }

    [Fact]
    public void InvalidEncodingAndTruncatedCodeUnitsAreRejected()
    {
        foreach (var bytes in new[] { new byte[] { 0xff, 0xfd }, new byte[] { 0xff, 0xfe, 0x41 },
                     new byte[] { 0, 0, 0xfe, 0xff, 0, 0, 0xff } })
            Assert.Equal(SyncResult.InvalidConfiguration, Calibration.Plan(bytes, Old.ToByteArray(), [Wheel]).Result);
    }

    [Fact]
    public void MalformedDocumentsMissingFieldsAndAmbiguousYamlNeverProduceWrites()
    {
        string[] invalid = [
            "", "# only comment", "null", "CalibrationInfo: []", "CalibrationInfo: {DeviceList: {}}",
            Header + "  - null", Header + "  - InstanceGUID: inválido", Header + "  - InstanceGUID: []",
            Header + $"  - InstanceGUID: '{Guid.Empty:B}'", Header + $"  - InstanceGUID: '{Old:B}'\n    ProductGUID: null",
            Profile + $"    InstanceGUID: '{Current:B}'", Profile + $"    instanceGuid: '{Current:B}'",
            Profile + "---\nsecond: document", "alias: &a value\n" + Profile, Profile + "unfinished: [",
            Profile + "deep: " + new string('[', 100) + "0" + new string(']', 100)
        ];
        foreach (var text in invalid)
        {
            var result = Plan(text);
            Assert.Equal(SyncResult.InvalidConfiguration, result.Result);
            Assert.Null(result.Yaml);
            Assert.Null(result.Controls);
        }
    }

    [Fact]
    public void EmptyInventoryAndUnconfiguredDevicesLeaveInputsUntouched()
    {
        var yaml = Encoding.UTF8.GetBytes(Profile);
        Assert.Equal(SyncResult.NoWheel, Calibration.Plan(yaml, [], []).Result);
        Assert.Equal(SyncResult.NoWheel, Calibration.Plan(yaml, [], [new(OtherProduct, OtherInstance)]).Result);
        Assert.Equal(SyncResult.InvalidConfiguration, Calibration.Plan(yaml, [], [new(Product, Guid.Empty)]).Result);
    }

    [Fact]
    public void NullInputsAreRejectedAtTheBoundary()
    {
        Assert.Throws<ArgumentNullException>(() => Calibration.Plan(null!, [], []));
        Assert.Throws<ArgumentNullException>(() => Calibration.Plan([], null!, []));
        Assert.Throws<ArgumentNullException>(() => Calibration.Plan([], [], null!));
    }

    [Fact]
    public void TruncatedOrUnsupportedControlsRejectEvenWhenTheyContainTheCompleteGuid()
    {
        var valid = ControlsFixture.Axis(Product, Old);
        for (var length = 0; length < valid.Length; length++)
            Assert.Equal(SyncResult.InconsistentControls, Plan(Profile, valid[..length]).Result);
        foreach (var offset in new[] { 0, 4, 8, 159, 163, 167, 171, valid.Length - 1 })
        {
            var corrupted = (byte[])valid.Clone();
            corrupted[offset] = 255;
            Assert.Equal(SyncResult.InconsistentControls, Plan(Profile, corrupted).Result);
        }
        var opaque = ControlsFixture.Axis(OtherProduct, OtherInstance);
        Old.TryWriteBytes(opaque.AsSpan(32, 16));
        Assert.Equal(SyncResult.InconsistentControls, Plan(Profile, opaque).Result);
        var unsupported = ControlsFixture.Build(("Steer", 1, Old, Product, Guid.Empty), ("Unknown", 16, Old, Product, Guid.Empty));
        Assert.Equal(SyncResult.InconsistentControls, Plan(Profile, unsupported).Result);
    }

    [Fact]
    public void ConflictingBinaryProductPreventsEvenAPartialMigration()
    {
        var binary = ControlsFixture.Build(("Steer", 1, Old, Product, Guid.Empty), ("Shift", 2, Guid.Empty, Old, OtherProduct));
        var original = (byte[])binary.Clone();
        var result = Plan(Profile, binary);
        Assert.Equal(SyncResult.InconsistentControls, result.Result);
        Assert.Null(result.Controls);
        Assert.Null(result.Yaml);
        Assert.Equal(original, binary);
        Assert.Equal(SyncResult.Updated, Plan(Profile, ControlsFixture.Axis(Guid.Empty, Old)).Result);
    }

    [Fact]
    public void UnpaddedV20EndsAtTheLastBindingAndRemainsUnpadded()
    {
        static byte[] WithoutTrailer(byte[] padded)
        {
            var bytes = padded[..^2];
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), bytes.Length - 12);
            return bytes;
        }

        var result = Plan(Profile, WithoutTrailer(ControlsFixture.Axis(Product, Old)));
        Assert.Equal(SyncResult.Updated, result.Result);
        Assert.Equal(WithoutTrailer(ControlsFixture.Axis(Product, Current)), result.Controls);
        Assert.Equal(SyncResult.Equal, Calibration.Plan(result.Yaml!, result.Controls!, [Wheel]).Result);
    }

    [Fact]
    public void AnotherBoundInstanceOfThisProductPreventsPartialMigrationAndFalseEqual()
    {
        foreach (Guid configured in new[] { Old, Current })
        {
            var cfg = ControlsFixture.Build(("Steer", 1, Current, Product, Guid.Empty),
                ("OldOtherWheel", 2, Guid.Empty, OtherInstance, Product));
            var result = Plan(Header + Record(Product, configured), cfg);
            Assert.Equal(SyncResult.InconsistentControls, result.Result);
            Assert.Null(result.Controls);
            Assert.Null(result.Yaml);
        }
    }
}

internal static class ControlsFixture
{
    internal static byte[] Axis(Guid product, Guid instance) =>
        Build(("Steer", 1, instance, product, Guid.Empty));

    internal static byte[] Build(params (string Name, int Kind, Guid Slot0, Guid Slot1, Guid Slot2)[] actions)
    {
        using var records = new MemoryStream();
        using var bindings = new BinaryWriter(records);
        foreach (var action in actions)
        {
            bindings.Write(Encoding.ASCII.GetBytes(action.Name));
            bindings.Write((byte)0);
            bindings.Write(0);
            bindings.Write(0);
            bindings.Write(action.Kind);
            bindings.Write(0);
            bindings.Write(0);
            bindings.Write(action.Slot0.ToByteArray());
            bindings.Write(action.Slot1.ToByteArray());
            bindings.Write(action.Slot2.ToByteArray());
        }
        var body = records.ToArray();
        using var result = new MemoryStream();
        using var cfg = new BinaryWriter(result);
        cfg.Write("GFCC"u8);
        cfg.Write(20);
        cfg.Write(147 + 12 + body.Length + 2);
        cfg.Write(new byte[147]);
        cfg.Write("LRTC"u8);
        cfg.Write(8);
        cfg.Write(body.Length);
        cfg.Write(body);
        cfg.Write("  "u8);
        return result.ToArray();
    }
}
