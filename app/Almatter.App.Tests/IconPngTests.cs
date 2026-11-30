using System;
using System.IO;
using Almatter.App.Services;

namespace Almatter.App.Tests;

public class IconPngTests
{
    private static readonly byte[] Png256 = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
    private static readonly byte[] Png64 = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9];
    private static readonly byte[] Bitmap = [0x28, 0, 0, 0, 1, 2, 3, 4, 5];

    /// <summary>An .ico with the given (side, image) entries, images laid out after the directory.</summary>
    private static byte[] Ico(params (byte Side, byte[] Image)[] entries)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)entries.Length);
        var offset = 6 + 16 * entries.Length;
        foreach (var (side, image) in entries)
        {
            writer.Write(side);
            writer.Write(side);
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write((uint)image.Length);
            writer.Write((uint)offset);
            offset += image.Length;
        }
        foreach (var (_, image) in entries)
        {
            writer.Write(image);
        }
        return stream.ToArray();
    }

    [Fact]
    public void PicksTheLargestPngEntry()
    {
        var ico = Ico((16, Bitmap), (64, Png64), (0, Png256));
        Assert.Equal(Png256, IconPng.Largest(ico));
    }

    [Fact]
    public void IgnoresBitmapEntries()
    {
        Assert.Null(IconPng.Largest(Ico((0, Bitmap))));
    }

    [Fact]
    public void RejectsWhatIsNotAnIcon()
    {
        Assert.Null(IconPng.Largest([]));
        Assert.Null(IconPng.Largest(Png256));
    }

    [Fact]
    public void SkipsEntriesPointingOutsideTheFile()
    {
        var ico = Ico((0, Png256));
        // Claim the image is far longer than the file.
        BitConverter.GetBytes(uint.MaxValue).CopyTo(ico, 6 + 8);
        Assert.Null(IconPng.Largest(ico));
    }

    [Fact]
    public void ToleratesATruncatedDirectory()
    {
        var ico = Ico((0, Png256));
        ico[4] = 50; // says 50 entries, holds one
        Assert.Equal(Png256, IconPng.Largest(ico));
    }

    [Fact]
    public void EveryShippedTintHasAPng()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Almatter.App", "Assets", "AppIcons");
        foreach (var file in Directory.GetFiles(folder, "*.ico"))
        {
            Assert.NotNull(IconPng.Largest(File.ReadAllBytes(file)));
        }
    }
}
