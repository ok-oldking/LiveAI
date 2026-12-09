using System.Text.Json;

namespace LiveAI.Core.Pets;

/// <summary>A Codex-format pet: pet.json plus a 1536-px-wide sprite sheet of 192×208 frames.</summary>
public sealed record PetInfo(string Directory, string DisplayName, string SpritesheetPath, int SpriteVersion)
{
    public const int FrameWidth = 192;
    public const int FrameHeight = 208;
    public int Rows => SpriteVersion == 2 ? 11 : 9;
}

/// <summary>Animation rows and per-frame durations, in milliseconds.</summary>
public static class PetAnimations
{
    public static readonly IReadOnlyDictionary<string, (int Row, int[] Durations)> All = new Dictionary<string, (int, int[])>
    {
        ["idle"] = (0, [280, 110, 110, 140, 140, 320]),
        ["running-right"] = (1, [120, 120, 120, 120, 120, 120, 120, 220]),
        ["running-left"] = (2, [120, 120, 120, 120, 120, 120, 120, 220]),
        ["waving"] = (3, [140, 140, 140, 280]),
        ["jumping"] = (4, [140, 140, 140, 140, 280]),
        ["failed"] = (5, [140, 140, 140, 140, 140, 140, 140, 240]),
        ["waiting"] = (6, [150, 150, 150, 150, 150, 260]),
        ["running"] = (7, [120, 120, 120, 120, 120, 220]),
        ["review"] = (8, [150, 150, 150, 150, 150, 280]),
    };
}

public static class PetCatalog
{
    public const string DefaultPetFolder = "feibi-jiubi";

    public static string DefaultPetDirectory => Path.Combine(AppPaths.BundledPetsDirectory, DefaultPetFolder);

    public static IReadOnlyList<PetInfo> Available()
    {
        var pets = new List<PetInfo>();
        foreach (var root in new[] { AppPaths.BundledPetsDirectory, AppPaths.DownloadedPetsDirectory })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var folder in Directory.GetDirectories(root).Order())
            {
                var pet = Load(folder);
                if (pet is not null) pets.Add(pet);
            }
        }
        return pets;
    }

    public static PetInfo? Load(string path)
    {
        var manifest = Directory.Exists(path) ? Path.Combine(path, "pet.json") : path;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifest).TrimStart('﻿'));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var folder = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
            var name = root.TryGetProperty("displayName", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : Path.GetFileName(folder);
            var sheet = root.TryGetProperty("spritesheetPath", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "spritesheet.webp";
            var version = root.TryGetProperty("spriteVersionNumber", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 1;
            if (version is not (1 or 2)) return null;
            var sheetPath = Path.Combine(folder, sheet);
            return File.Exists(sheetPath) ? new PetInfo(folder, name, sheetPath, version) : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
