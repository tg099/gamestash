using System.Runtime.CompilerServices;
using Gamestash.Steam;
using SteamKit2;

namespace Gamestash.Tests.Steam;

/// <summary>
/// PICS data recorded from Steam (anonymous logon, November 2026): CS2 (730), TF2 (440), the Steamworks
/// Common Redistributables (228980), Steamworks SDK Redist (1007), the anonymous package 17906, and the
/// real manifest of depot 1004.
/// </summary>
internal static class Fixtures
{
    private static string Dir([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "Fixtures");

    public static string PathOf(string name) => Path.Combine(Dir(), name);

    public static KeyValue Kv(string name) => KeyValue.LoadAsText(PathOf(name)) ?? throw new InvalidOperationException(name);

    public static AppInfo App(uint id) => Pics.ParseApp(id, 1, Kv($"app_{id}.vdf"));

    public static IReadOnlyDictionary<uint, AppInfo> All() => new[] { 730u, 440u, 228980u, 1007u }.ToDictionary(id => id, App);
}
