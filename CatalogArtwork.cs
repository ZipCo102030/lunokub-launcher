using System;
using System.Collections.Generic;

namespace Lunokub;

internal static class CatalogArtwork
{
    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cdn.modrinth.com", "media.forgecdn.net", "mediafilez.forgecdn.net", "edge.forgecdn.net",
        "cdn.feed-the-beast.com", "cdn.modpacks.ch", "cdn.atlauncher.com", "dist.creeper.host",
        "cdn.technicpack.net", "static.technicpack.net"
    };

    public static Uri? SafeUri(string? address) => LauncherRelease.Https(address) is Uri uri &&
        uri.IsDefaultPort && Hosts.Contains(uri.Host) ? uri : null;
}
