using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace Lunokub;

internal enum TextureKind
{
    Skin,
    Cape
}

internal sealed record PlayerAppearance(bool Slim = false, byte[]? Skin = null, byte[]? Cape = null);

internal sealed class CharacterStore(string directory)
{
    public PlayerAppearance Load(string nickname)
    {
        string path = PlayerPath(nickname);
        if (File.Exists(path))
        {
            using var input = File.OpenRead(path);
            if (input.Length > 3 * 1024 * 1024)
                throw new InvalidDataException("Файл внешности слишком большой.");
            var value = JsonSerializer.Deserialize<PlayerAppearance>(input)
                ?? throw new InvalidDataException("Файл внешности пуст.");
            Validate(value);
            return value;
        }

        return MigrateLegacy(nickname) ?? new PlayerAppearance();
    }

    public void Save(string nickname, PlayerAppearance appearance)
    {
        Validate(appearance);
        Write(PlayerPath(nickname), JsonSerializer.SerializeToUtf8Bytes(appearance), overwrite: true);
    }

    public static byte[] Import(TextureKind kind, string path)
    {
        byte[] bytes = ReadTexture(path);
        Decode(bytes, kind);
        return bytes;
    }

    private string PlayerPath(string nickname)
    {
        if (!LauncherSettings.IsPlayerName(nickname))
            throw new ArgumentException("Недопустимый ник игрока.", nameof(nickname));
        return Path.Combine(directory, "local", "player-" + nickname.ToLowerInvariant() + ".json");
    }

    private PlayerAppearance? MigrateLegacy(string nickname)
    {
        string skinPath = Path.Combine(directory, "skin.png");
        string capePath = Path.Combine(directory, "cape.png");
        string modelPath = Path.Combine(directory, "skin-model.txt");
        if (!File.Exists(skinPath) && !File.Exists(capePath) && !File.Exists(modelPath))
            return null;

        string claimPath = Path.Combine(directory, "legacy-owner.txt");
        if (!File.Exists(claimPath))
        {
            try
            {
                Write(claimPath, Encoding.UTF8.GetBytes(nickname), overwrite: false);
            }
            catch (IOException) when (File.Exists(claimPath))
            {
                // Another window has already selected the owner of the previous appearance.
            }
        }
        if (!string.Equals(File.ReadAllText(claimPath).Trim(), nickname, StringComparison.OrdinalIgnoreCase))
            return null;

        var appearance = new PlayerAppearance(
            File.Exists(modelPath) && File.ReadAllText(modelPath).Trim() == "slim",
            File.Exists(skinPath) ? ReadTexture(skinPath) : null,
            File.Exists(capePath) ? ReadTexture(capePath) : null);
        Save(nickname, appearance);
        return appearance;
    }

    private static void Validate(PlayerAppearance appearance)
    {
        if (appearance.Skin is not null)
            Decode(appearance.Skin, TextureKind.Skin);
        if (appearance.Cape is not null)
            Decode(appearance.Cape, TextureKind.Cape);
    }

    private static byte[] ReadTexture(string path)
    {
        using var source = File.OpenRead(path);
        if (source.Length is <= 0 or > 1024 * 1024)
            throw new InvalidDataException("Выберите непустой PNG размером до 1 МБ.");
        var buffer = new byte[(int)source.Length];
        source.ReadExactly(buffer);
        return buffer;
    }

    internal static BitmapSource Decode(byte[] bytes, TextureKind kind)
    {
        if (bytes.Length is <= 0 or > 1024 * 1024)
            throw new InvalidDataException("Выберите непустой PNG размером до 1 МБ.");
        using var stream = new MemoryStream(bytes, writable: false);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        BitmapFrame texture = decoder.Frames[0];
        bool valid = kind == TextureKind.Skin
            ? texture.PixelWidth == 64 && texture.PixelHeight is 32 or 64
            : texture.PixelWidth is 64 or 128 or 256 && texture.PixelHeight * 2 == texture.PixelWidth;
        if (!valid)
            throw new InvalidDataException(kind == TextureKind.Skin
                ? "Для скина нужен PNG 64×64 или 64×32."
                : "Для предпросмотра плаща нужен PNG 64×32, 128×64 или 256×128.");

        var result = new WriteableBitmap(texture);
        result.Freeze();
        return result;
    }

    private static void Write(string path, ReadOnlySpan<byte> bytes, bool overwrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
