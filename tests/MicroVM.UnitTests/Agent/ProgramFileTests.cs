using System.Buffers.Binary;
using MicroVM.Agent;

namespace MicroVM.UnitTests.Agent;

public class ProgramFileTests
{
    [Theory]
    [InlineData("#!/bin/sh\necho", "/bin/sh")]
    [InlineData("#!/bin/sh", "/bin/sh")]
    [InlineData("#! \t/usr/bin/env bash \nx", "/usr/bin/env")]
    [InlineData("#!/bin/sh\r\necho", "/bin/sh\r")] // Windows line endings: the kernel looks for that name too
    [InlineData("#!\n", null)]
    [InlineData("echo hi\n", null)]
    [InlineData("", null)]
    public void AScriptNamesItsInterpreter(string script, string? interpreter) =>
        Assert.Equal(interpreter, ProgramFile.FindInterpreter(Encoding.UTF8.GetBytes(script)));

    [Fact]
    public void AProgramNamesItsLoader() =>
        Assert.Equal("/lib/ld.so", ProgramFile.FindInterpreter(Elf("/lib/ld.so")));

    [Fact]
    public void AStaticOrDamagedProgramNamesNone()
    {
        byte[] elf = Elf("/lib/ld.so");
        for (int length = 0; length < elf.Length; length++)
            Assert.Null(ProgramFile.FindInterpreter(elf.AsSpan(0, length)));

        elf[64 + 56] = 1; // PT_LOAD instead of PT_INTERP
        Assert.Null(ProgramFile.FindInterpreter(elf));

        byte[] farAway = Elf("/lib/ld.so");
        BinaryPrimitives.WriteUInt64LittleEndian(farAway.AsSpan(32), ulong.MaxValue);
        Assert.Null(ProgramFile.FindInterpreter(farAway));
    }

    /// <summary>A 64-bit ELF header, a PT_LOAD and a PT_INTERP segment, and the loader's name.</summary>
    private static byte[] Elf(string loader)
    {
        const int Header = 64,
            Segment = 56;
        byte[] name = [.. Encoding.ASCII.GetBytes(loader), 0];
        byte[] elf = new byte[Header + 2 * Segment + name.Length];
        "\x7f"u8.CopyTo(elf);
        "ELF"u8.CopyTo(elf.AsSpan(1));
        (elf[4], elf[5]) = (2, 1); // 64-bit, little-endian
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(32), Header);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(56), 2);
        elf[Header] = 1;
        Span<byte> interpreter = elf.AsSpan(Header + Segment);
        interpreter[0] = 3;
        BinaryPrimitives.WriteUInt64LittleEndian(interpreter[8..], Header + 2 * Segment);
        BinaryPrimitives.WriteUInt64LittleEndian(interpreter[32..], (ulong)name.Length);
        name.CopyTo(elf.AsSpan(Header + 2 * Segment));
        return elf;
    }
}
