namespace AhsAnnotate.ResourceUhd;

/// <summary>AnyInk.Resource.Uhd.dll contract marker (item 4):
/// the lazy loader (IUhdResourceService) loads this assembly
/// by name only on a UHD panel and checks
/// <see cref="ContractVersion"/> by reflection before any
/// pack URI into it is used. The assets themselves are WPF
/// resources under Assets/ (logo.png, logo-dark.png,
/// icon.png, pdf-v3.ico, project-v2.ico) — the same artwork
/// as the default pack, at full size. Nothing in the main
/// app references this type at compile time.</summary>
public static class UhdResourcePack
{
    public const int ContractVersion = 1;

    public static readonly string[] AssetNames =
    {
        "logo.png", "logo-dark.png", "icon.png",
        "pdf-v3.ico", "project-v2.ico",
    };
}
