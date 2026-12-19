using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ShutUp;

[BepInPlugin(PluginGUID, PluginName, PluginVersion)]
internal class ShutUp : BaseUnityPlugin
{
    public const string PluginGUID = "orax.ShutUp";
    public const string PluginName = "ShutUp";
    public const string PluginVersion = "0.2.0";

    internal static ManualLogSource Log;

    private static ConfigEntry<bool> _enabled;
    private static ConfigEntry<string> _mutedSounds;
    private static ConfigEntry<string> _mutedPrefabs;
    private static ConfigEntry<bool> _logSoundNames;
    private static ConfigEntry<string> _logNameFilter;

    // The names the player asked to mute. Whole names, case-sensitive. A sound is muted when the
    // name of its object or of its clip is in the sound list, or when the prefab it belongs to is
    // in the prefab list.
    private static readonly HashSet<string> MutedSoundNames = new(StringComparer.Ordinal);
    private static readonly HashSet<string> MutedPrefabNames = new(StringComparer.Ordinal);

    // The sounds already written to the log, so a sound read again and again does not fill the log.
    private static readonly HashSet<string> LoggedSounds = new(StringComparer.Ordinal);

    // The muted sounds, by instance ID. The AudioSource is kept, so a sound can come back when its
    // name leaves the config or when the mod is turned off. The game reads some sounds only once.
    private static readonly Dictionary<int, AudioSource> MutedSources = new();

    private Harmony _harmony;

    private void Awake()
    {
        Log = base.Logger;
        BindConfig();

        _enabled.SettingChanged += (sender, args) => RefreshMutes();
        _mutedSounds.SettingChanged += (sender, args) => RefreshMutes();
        _mutedPrefabs.SettingChanged += (sender, args) => RefreshMutes();
        RefreshMutes();

        _harmony = new Harmony(PluginGUID);
        _harmony.PatchAll();

        Log.LogInfo(
            $"{PluginName} has landed. {MutedSoundNames.Count} sound name(s) and {MutedPrefabNames.Count} prefab name(s) muted."
        );
    }

    private void OnDestroy()
    {
        _harmony?.UnpatchSelf();
    }

    private void BindConfig()
    {
        _enabled = Config.Bind(
            "General",
            "Enabled",
            true,
            "Set to false to disable the mod without uninstalling it."
        );

        _mutedSounds = Config.Bind(
            "Sounds",
            "Muted sounds",
            "sfx_chicken_eat,sfx_chicken_idle_vocal,sfx_deer_alerted,sfx_deer_idle,sfx_wolf_haul",
            "Comma separated list of the exact sound effect names to mute.\n"
                + "The name of the object and the name of its audio clip both work.\n"
                + "Names are matched case-sensitively, and the whole name has to match: 'sfx_wolf' does not mute 'sfx_wolf_haul'.\n"
                + "When the object name is generic, like 'SFX' under a portal, mute the prefab instead: see 'Muted prefabs'.\n"
                + "The '(Clone)' suffix is ignored, so names copied from the log work as they are.\n"
                + "Turn on 'Log sound names' to find the names the game uses: they are written to the BepInEx log."
        );

        _mutedPrefabs = Config.Bind(
            "Sounds",
            "Muted prefabs",
            "portal_wood,portal_stone",
            "Comma separated list of the exact prefab names to mute. Every sound under a muted prefab is muted.\n"
                + "For example 'portal_wood' mutes the sound of a portal, but not the statue that uses the same clip.\n"
                + "A sound created on its own, like 'fx_portal_connected', is its own prefab, so its name works in both lists.\n"
                + "The '(Clone)' suffix is ignored, so names copied from the log work as they are."
        );

        _logSoundNames = Config.Bind(
            "Debug",
            "Log sound names",
            false,
            "Write the name of every sound effect created by the game to the BepInEx log.\n"
                + "Useful to find out which names to put in 'Muted sounds' or 'Muted prefabs'."
        );

        _logNameFilter = Config.Bind(
            "Debug",
            "Log name filter",
            string.Empty,
            "Only log a sound when its object name, its clip name or its prefab name contains this text, ignoring case.\n"
                + "Leave empty to log every sound name."
        );
    }

    /// <summary>
    /// Reads the names to mute, then gives back the sounds that are no longer listed, and every
    /// sound when the mod is turned off. The game reads some sounds only once, so the sounds cannot
    /// wait for their next read to come back.
    /// </summary>
    private static void RefreshMutes()
    {
        MutedSoundNames.Clear();
        MutedPrefabNames.Clear();

        if (_enabled.Value)
        {
            ReadNames(_mutedSounds.Value, MutedSoundNames);
            ReadNames(_mutedPrefabs.Value, MutedPrefabNames);
        }

        foreach (int id in new List<int>(MutedSources.Keys))
        {
            AudioSource source = MutedSources[id];
            if (source != null && new SoundNames(source).IsMuted())
            {
                continue;
            }

            if (source != null)
            {
                source.mute = false;
            }

            MutedSources.Remove(id);
        }
    }

    private static void ReadNames(string list, HashSet<string> names)
    {
        foreach (string entry in list.Split(','))
        {
            string name = entry.Trim();
            if (name.Length > 0)
            {
                names.Add(name);
            }
        }
    }

    /// <summary>
    /// Logs the name of a sound when logging is on, and mutes the sound when its name is in the
    /// config. Muting the AudioSource is enough: 'mute' is separate from the volume, so nothing the
    /// game does to the volume can bring the sound back.
    /// </summary>
    private static void HandleSound(AudioSource source)
    {
        if (source == null)
        {
            return;
        }

        SoundNames names = new(source);

        // The log line is written once for each sound. The mute is checked every time, so a name
        // added in the config works on the next read of the sound, without a restart.
        if (_logSoundNames.Value && names.ShouldLog() && LoggedSounds.Add(names.Key))
        {
            Log.LogInfo($"Sound effect name: {names.Describe()}");
        }

        if (names.IsMuted())
        {
            source.mute = true;
            MutedSources[names.Id] = source;
        }
    }

    private static string CleanName(string name)
    {
        // Removes the "(Clone)" suffix Unity adds to instances, so the name in the log, the name
        // typed in the config and the name compared all match.
        return string.IsNullOrEmpty(name)
            ? string.Empty
            : name.Trim().Replace("(Clone)", string.Empty).Trim();
    }

    /// <summary>
    /// The three names of a sound: the name of its object, the name of its clip, and the name of the
    /// prefab it belongs to. The object and clip names go in 'Muted sounds'. The prefab name goes in
    /// 'Muted prefabs': it gives a name to sounds whose object name is a generic word, like 'SFX'
    /// under 'portal_wood(Clone)', and it mutes one object without muting the other objects that use
    /// the same clip.
    /// </summary>
    private readonly struct SoundNames
    {
        public readonly int Id;
        public readonly string Object;
        public readonly string Clip;
        public readonly string Root;

        public SoundNames(AudioSource source)
        {
            Id = source.GetInstanceID();
            Object = CleanName(source.gameObject.name);
            Clip = source.clip != null ? CleanName(source.clip.name) : string.Empty;

            Transform root = source.transform;
            while (root.parent != null)
            {
                root = root.parent;
            }

            Root = CleanName(root.name);
        }

        public string Key => $"{Id}:{Clip}";

        public bool IsMuted()
        {
            return MutedSoundNames.Contains(Object)
                || (Clip.Length > 0 && MutedSoundNames.Contains(Clip))
                || (Root.Length > 0 && MutedPrefabNames.Contains(Root));
        }

        /// <summary>
        /// An empty filter matches every name, and a part of a name is enough.
        /// </summary>
        public bool ShouldLog()
        {
            string filter = _logNameFilter.Value.Trim();

            return filter.Length == 0
                || Object.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
                || Clip.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
                || Root.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// The text written to the log, for example 'SFX (clip DarkMagic_StatueRumble_Loop) in portal_wood'.
        /// </summary>
        public string Describe()
        {
            string clip = Clip.Length > 0 && Clip != Object ? $" (clip {Clip})" : "";
            string root = Root != Object ? $" in {Root}" : "";

            return $"{Object}{clip}{root}";
        }
    }

    /// <summary>
    /// Most sound effects in Valheim are a ZSFX component.
    /// </summary>
    [HarmonyPatch(typeof(ZSFX), nameof(ZSFX.Awake))]
    private static class ZSFXMutePatch
    {
        private static void Postfix(ZSFX __instance)
        {
            HandleSound(__instance.GetComponent<AudioSource>());
        }
    }

    /// <summary>
    /// The hum of a portal has no ZSFX: it is a plain AudioSource in the children of the portal,
    /// maybe on an inactive object, so inactive children are read too. UpdatePortal runs every half
    /// second for every portal, so a portal already in the world when the mod loads is read too,
    /// and a name added in the config works without a restart.
    /// </summary>
    [HarmonyPatch(typeof(TeleportWorld), "UpdatePortal")]
    private static class PortalSoundPatch
    {
        private static void Postfix(TeleportWorld __instance)
        {
            foreach (AudioSource source in __instance.GetComponentsInChildren<AudioSource>(true))
            {
                HandleSound(source);
            }
        }
    }

    /// <summary>
    /// The sound a portal makes when it links up is created by its effect list, with
    /// Object.Instantiate and without a ZSFX.
    /// </summary>
    [HarmonyPatch(typeof(EffectList), nameof(EffectList.Create))]
    private static class EffectListSoundPatch
    {
        // Effects without audio are remembered, so they cost nothing after the first time.
        private static readonly HashSet<string> WithoutAudio = new(StringComparer.Ordinal);

        private static void Postfix(GameObject[] __result)
        {
            foreach (GameObject effect in __result)
            {
                if (effect == null || WithoutAudio.Contains(effect.name))
                {
                    continue;
                }

                AudioSource[] sources = effect.GetComponentsInChildren<AudioSource>(true);
                if (sources.Length == 0)
                {
                    WithoutAudio.Add(effect.name);
                    continue;
                }

                foreach (AudioSource source in sources)
                {
                    HandleSound(source);
                }
            }
        }
    }

    /// <summary>
    /// Another case of a sound without ZSFX: the volume is faded by an EffectFade, which plays the
    /// AudioSource of its children.
    /// </summary>
    [HarmonyPatch(typeof(EffectFade), "Awake")]
    private static class EffectFadeSoundPatch
    {
        private static void Postfix(EffectFade __instance)
        {
            HandleSound(__instance.GetComponentInChildren<AudioSource>());
        }
    }
}
