using System;

namespace AhsAnnotate.Models;

/// <summary>AnyInk.Resource.dll entry points (Note-like separate
/// resource module, 2026-12-27): the theme dictionary and every
/// logo/icon/creator asset live in this assembly, so all pack
/// URIs name it explicitly. The App shell merges
/// <see cref="ThemeDictionaryUri"/> into Application.Resources;
/// nothing else in the exe carries theme/icon resources.
/// Item 4: this is the lighter DEFAULT pack (large rasters
/// right-sized, same artwork); full-size originals live in
/// the lazy AnyInk.Resource.Uhd.dll, loaded only on a UHD
/// panel via IUhdResourceService, with this pack as fallback.</summary>
public static class ResourceModule
{
    public const string AssemblyName = "AnyInk.Resource";

    public const string ThemeDictionaryUri =
        "pack://application:,,,/AnyInk.Resource;component/Theme.xaml";

    public static string AssetUriString(string fileName) =>
        "pack://application:,,,/AnyInk.Resource;component/Assets/"
        + fileName;

    // pack:// is registered by WPF at runtime; headless tests
    // check AssetUriString instead of constructing the Uri.
    public static Uri AssetUri(string fileName) =>
        new(AssetUriString(fileName), UriKind.Absolute);

    public static Uri LogoUri(bool dark) =>
        AssetUri(dark ? "logo-dark.png" : "logo.png");
}
