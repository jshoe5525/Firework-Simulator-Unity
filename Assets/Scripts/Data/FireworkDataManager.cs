// FireworkDataManager.cs
// Singleton MonoBehaviour that loads every FireworkData JSON file from
// StreamingAssets at startup and caches them into typed dictionaries.
//
// DEPENDENCY: Newtonsoft.Json for Unity
//   Package Manager → Add package by name → com.unity.nuget.newtonsoft-json
//
// INSPECTOR NOTE: [Serializable] on a class makes nested structs expand in the
// Inspector. However, Unity's built-in serializer does not support Dictionary<,>
// — those fields show as unsupported in the Inspector but work correctly at
// runtime. All data access should go through the public properties below.

using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace FireworkSim.Data
{
    // ──────────────────────────────────────────────────────────────────────────
    // Global Environment
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class GlobalEnvironment
    {
        public float   air_density_kg_m3;
        public float   gravity_m_s2;
        public float[] wind_velocity_mps;      // [x, y, z] Unity world space (+X right, +Y up, +Z forward)
        public float   humidity_impact_factor;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Physics Profiles  (physics_profiles.json → profiles)
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class PhysicsProfile
    {
        public float  drag_coefficient_multiplier;
        public float  gravity_scale_multiplier;
        public float  velocity_multiplier;
        public string description;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Compositions  (compositions.json → compositions)
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class Composition
    {
        public string label;
        public float  energy_density;    // normalised; black_powder = 1.0
        public float  burn_rate_mps;
        public float  expansion_rate;
        public string description;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Lift Charges  (lift_charges.json → lift_profiles)
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class LiftProfile
    {
        public string description;
        public float  muzzle_velocity_mps;
        public string lift_composition_ref;
        public float  lift_mass_grams;
        public float  expansion_force_newtons;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Effects Library  (effects_library.json → effects)
    //   Maps break_type_ref → spatial distribution algorithm + physics profile.
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class EffectEntry
    {
        public string spatial_distribution_model; // algorithm name, not a visual hint
        public string physics_profile_id;
        public string description;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Star Chemistry  (star_chemistry.json → chemistries)
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class StarChemistry
    {
        public string color_signature;    // peak emission hex color e.g. "#CC1100"
        public float  burn_rate_mps;
        public float  luminosity_candela;
        public float  smoke_coefficient;  // 0.0 smokeless → 1.0 max opacity
        public string description;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Behavior Modifiers  (behavior_modifiers.json → modifiers)
    //   One class covers all four modifier types; unused fields default to 0.
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class ModifierParameters
    {
        // crossette — fragmentation
        public int   fragment_count;
        public int   split_delay_ms;
        public float fragmentation_force_newtons;
        public float fragment_divergence_angle_degrees;
        // leaves — emission
        public int   trail_count_per_star;
        public float separation_velocity_mps;
        public float flutter_frequency_hz;
        public float flutter_amplitude_meters;
        public int   emission_start_delay_ms;
        public int   emission_duration_ms;
        // fish — trajectory
        public float direction_change_frequency_hz;
        public float lateral_deviation_force_newtons;
        public float randomness_factor;
        // tourbillion — trajectory
        public float rotation_rate_rpm;
        public float corkscrew_radius_meters;
        public float axis_wobble_degrees;
    }

    [Serializable]
    public class BehaviorModifier
    {
        public string             category;    // "fragmentation" | "emission" | "trajectory"
        public string             description;
        public ModifierParameters parameters;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Effect Properties  (effect_properties.json → effects)
    //   Maps effect_type → per-star simulation parameters for the particle engine.
    //   One parameter class covers all seven effect types; unused fields = 0.
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class EffectParameters
    {
        // solid — continuous_emission
        public float luminosity_variance_percent;
        public float flicker_frequency_hz;
        // strobe — pulsed_emission
        public float flash_frequency_hz;
        public float flash_duration_ms;
        public float peak_luminosity_multiplier;
        public float off_luminosity_multiplier;
        // crackle — micro_detonation
        public float burst_interval_ms;
        public float micro_burst_force_newtons;
        public int   fragment_count_per_burst;
        public float fragment_velocity_mps;
        public float fragment_lifespan_ms;
        // glitter — continuous_emission (spark)
        public float spawn_rate_hz;
        public float particle_lifespan_ms;
        public float initial_velocity_mps;
        public float luminosity_half_life_ms;
        // ghost + time_rain — delayed_ignition
        public float ignition_delay_ms;
        public float burn_onset_duration_ms;
        public float terminal_velocity_mps;
        public float spread_radius_meters;
        // color-changing — continuous_emission
        public float transition_blend_overlap_ms;
    }

    [Serializable]
    public class EffectProperty
    {
        public string           category;    // subsystem tag for the renderer
        public string           description;
        public EffectParameters parameters;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Variation Registry  (variation_registry.json)
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class ColorSet
    {
        public string   description;
        public string[] colors;                  // hex colors per layer
        public int[]    ratios;                  // % split per layer, sums to 100
        public string   default_effect_type;
        public bool     multi_color_layer;
        public string[] chemistry_refs;
        public string[] layer_effect_overrides;  // null when unused
    }

    [Serializable]
    public class CaliberScale
    {
        public float individual_star_weight_grams;
        public int   total_payload_weight_grams;
        public float shell_casing_weight_grams;
    }

    [Serializable]
    public class EffectVariation
    {
        public string   description;
        public string   effect_type;    // overrides all star layer effect types
        public string[] modifier_refs;  // replaces (not appends to) merged modifier list
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Device Layouts  (device_layouts.json → layouts)
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class TubeData
    {
        public float[] directional_vector;        // [x, y, z] normalised, Unity Y-up
        public int     ignition_delay_ms;
        public string  override_lift_charge_ref;  // null when not present in JSON
    }

    [Serializable]
    public class DeviceLayout
    {
        public string         description;
        public List<TubeData> tubes;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // VFX Registry  (vfx_registry.json)
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class VFXRegistry
    {
        public Dictionary<string, string> effect_prefabs;    // effect_type  → prefab ID
        public Dictionary<string, string> modifier_prefabs;  // modifier_ref → prefab ID
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Shell Templates  (shell_templates.json — raw archetypes from the data lab)
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class BurstChargeDefaults
    {
        public string composition_ref;
        public float  mass_ratio;
        public int    containment_factor;
    }

    [Serializable]
    public class ShellTemplateDefaults
    {
        public float               caliber_inches;
        public string              color_set_ref;
        public string              effect_type;
        public float               burn_duration_seconds;
        public float               packing_density;
        public float               individual_star_weight_multiplier; // default 1.0
        public string              lift_charge_ref;
        public List<string>        modifier_refs;
        public BurstChargeDefaults burst_charge;
    }

    [Serializable]
    public class ShellTemplateConstraints
    {
        public List<float> valid_calibers;
        public float       min_burn_duration_seconds;
        public float       max_burn_duration_seconds;
        public float       lift_charge_caliber_threshold;
        public string      lift_charge_small;
        public string      lift_charge_large;
    }

    [Serializable]
    public class ShellTemplate
    {
        public string                   template_id;
        public string                   description;
        public string                   break_type_ref;
        public ShellTemplateDefaults    defaults;
        public ShellTemplateConstraints constraints;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Shell  (factory output — resolved shell produced by DataLab/shell_factory.py)
    //
    //   Pre-generate shells via Python, then place the resulting JSON files in:
    //     Assets/StreamingAssets/FireworkData/ResolvedShells/*.json
    //   FireworkDataManager will scan that folder on load and index them by id.
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable]
    public class StarLayer
    {
        public string[] color_sequence;
        public int      ratio;
        public string   effect_type;
        public string   chemistry_ref;
        public string   vfx_prefab_id;  // injected by factory post-physics pass
    }

    [Serializable]
    public class BurstCharge
    {
        public string composition_ref;
        public float  mass_ratio;
        public int    containment_factor;
        public int    burst_expansion_time_ms;  // computed, never hand-authored
    }

    [Serializable]
    public class PayloadParameters
    {
        public float individual_star_weight_grams;
        public int   total_payload_weight_grams;
        public float packing_density;
    }

    [Serializable]
    public class FuseLogic
    {
        public string primary_trigger;                    // "apogee" | "tube_exit"
        public string fallback_trigger;                   // "timer" | null
        public float  fuse_delay_seconds;
        public float  estimated_apogee_altitude_meters;
    }

    [Serializable]
    public class PhysicsMetadata
    {
        public float base_force_newtons;
        public int   star_count;
        public float charge_mass_grams;
        public float total_projectile_mass_grams;
        public float burst_radius_meters;
    }

    [Serializable]
    public class Shell
    {
        public string                     id;
        public string                     name;
        public float                      caliber_inches;
        public float                      shell_casing_weight_grams;
        public string                     break_type_ref;
        public string                     lift_charge_ref;
        public List<StarLayer>            star_layers;
        public float                      burn_duration_seconds;
        public PayloadParameters          payload_parameters;
        public FuseLogic                  fuse_logic;
        public BurstCharge                burst_charge;
        public GlobalEnvironment          global_environment;  // snapshot at assembly time
        public List<string>               modifier_refs;
        public Dictionary<string, string> modifier_vfx;        // modifier_ref → prefab ID
        public PhysicsMetadata            _physics_metadata;   // read-only engine data
        public List<string>               _warnings;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Internal deserialization wrappers  (not exposed publicly)
    // ──────────────────────────────────────────────────────────────────────────

    [Serializable] class PhysicsProfilesFile
    {
        public GlobalEnvironment                  global_environment;
        public Dictionary<string, PhysicsProfile> profiles;
    }
    [Serializable] class CompositionsFile
    { public Dictionary<string, Composition>     compositions; }
    [Serializable] class LiftChargesFile
    { public Dictionary<string, LiftProfile>     lift_profiles; }
    [Serializable] class EffectsLibraryFile
    { public Dictionary<string, EffectEntry>     effects; }
    [Serializable] class StarChemistryFile
    { public Dictionary<string, StarChemistry>   chemistries; }
    [Serializable] class BehaviorModifiersFile
    { public Dictionary<string, BehaviorModifier> modifiers; }
    [Serializable] class EffectPropertiesFile
    { public Dictionary<string, EffectProperty>  effects; }
    [Serializable] class VariationRegistryFile
    {
        public Dictionary<string, ColorSet>        color_sets;
        public Dictionary<string, CaliberScale>    caliber_scales;
        public Dictionary<string, EffectVariation> effect_variations;
    }
    [Serializable] class ShellTemplatesFile
    { public List<ShellTemplate> templates; }
    [Serializable] class DeviceLayoutsFile
    { public Dictionary<string, DeviceLayout> layouts; }

    // ──────────────────────────────────────────────────────────────────────────
    // FireworkDataManager
    // ──────────────────────────────────────────────────────────────────────────

    public class FireworkDataManager : MonoBehaviour
    {
        public static FireworkDataManager Instance { get; private set; }

        // ── Caches (populated by LoadAllData, read-only thereafter) ───────

        public GlobalEnvironment                   Environment       { get; private set; }
        public Dictionary<string, PhysicsProfile>  PhysicsProfiles   { get; private set; }
        public Dictionary<string, Composition>     Compositions      { get; private set; }
        public Dictionary<string, LiftProfile>     LiftProfiles      { get; private set; }
        public Dictionary<string, EffectEntry>     EffectsLibrary    { get; private set; }
        public Dictionary<string, StarChemistry>   StarChemistries   { get; private set; }
        public Dictionary<string, BehaviorModifier> BehaviorModifiers { get; private set; }
        public Dictionary<string, EffectProperty>  EffectProperties  { get; private set; }
        public Dictionary<string, ColorSet>        ColorSets         { get; private set; }
        public Dictionary<string, CaliberScale>    CaliberScales     { get; private set; }
        public Dictionary<string, EffectVariation> EffectVariations  { get; private set; }
        public Dictionary<string, ShellTemplate>   ShellTemplates    { get; private set; }
        public Dictionary<string, DeviceLayout>    DeviceLayouts     { get; private set; }
        public VFXRegistry                         VFX               { get; private set; }
        public Dictionary<string, Shell>           ResolvedShells    { get; private set; }

        public bool IsLoaded { get; private set; }

        const string DATA_FOLDER         = "FireworkData";
        const string RESOLVED_SUBFOLDER  = "ResolvedShells";

        // ── Lifecycle ──────────────────────────────────────────────────────

        void Awake()
        {
            if (Instance != null) { Destroy(gameObject); return; }
            Instance = this;
            DontDestroyOnLoad(gameObject);
        }

        void Start() => LoadAllData();

        // ── Core loader ────────────────────────────────────────────────────

        public void LoadAllData()
        {
            IsLoaded = false;

            // physics_profiles.json
            var physDoc     = Read<PhysicsProfilesFile>("physics_profiles.json");
            Environment     = physDoc.global_environment;
            PhysicsProfiles = physDoc.profiles;

            // compositions.json
            Compositions = Read<CompositionsFile>("compositions.json").compositions;

            // lift_charges.json
            LiftProfiles = Read<LiftChargesFile>("lift_charges.json").lift_profiles;

            // effects_library.json
            EffectsLibrary = Read<EffectsLibraryFile>("effects_library.json").effects;

            // star_chemistry.json
            StarChemistries = Read<StarChemistryFile>("star_chemistry.json").chemistries;

            // behavior_modifiers.json
            BehaviorModifiers = Read<BehaviorModifiersFile>("behavior_modifiers.json").modifiers;

            // effect_properties.json
            EffectProperties = Read<EffectPropertiesFile>("effect_properties.json").effects;

            // variation_registry.json
            var varDoc       = Read<VariationRegistryFile>("variation_registry.json");
            ColorSets        = varDoc.color_sets;
            CaliberScales    = varDoc.caliber_scales;
            EffectVariations = varDoc.effect_variations;

            // shell_templates.json — array in JSON, indexed by template_id here
            ShellTemplates = new Dictionary<string, ShellTemplate>();
            foreach (var t in Read<ShellTemplatesFile>("shell_templates.json").templates)
                ShellTemplates[t.template_id] = t;

            // device_layouts.json
            DeviceLayouts = Read<DeviceLayoutsFile>("device_layouts.json").layouts;

            // vfx_registry.json
            VFX = Read<VFXRegistry>("vfx_registry.json");

            // ResolvedShells — optional; scan when Python factory output is present.
            // Place generated *.json files in StreamingAssets/FireworkData/ResolvedShells/
            ResolvedShells = new Dictionary<string, Shell>();
            var resolvedDir = Path.Combine(Application.streamingAssetsPath, DATA_FOLDER, RESOLVED_SUBFOLDER);
            if (Directory.Exists(resolvedDir))
            {
                foreach (var filePath in Directory.GetFiles(resolvedDir, "*.json"))
                {
                    var shell = JsonConvert.DeserializeObject<Shell>(File.ReadAllText(filePath));
                    if (shell?.id != null)
                        ResolvedShells[shell.id] = shell;
                }
            }

            IsLoaded = true;
            Debug.Log(
                $"[FireworkDataManager] Ready — " +
                $"Profiles: {PhysicsProfiles.Count} | " +
                $"Templates: {ShellTemplates.Count} | " +
                $"Layouts: {DeviceLayouts.Count} | " +
                $"ResolvedShells: {ResolvedShells.Count}"
            );
        }

        // ── Fast-lookup helpers ────────────────────────────────────────────
        // Prefer these over direct dictionary access — they throw descriptive
        // exceptions on missing keys instead of silent KeyNotFoundException.

        public PhysicsProfile  GetProfile(string id)      => Require(PhysicsProfiles,  id, "PhysicsProfile");
        public Composition     GetComposition(string id)  => Require(Compositions,     id, "Composition");
        public LiftProfile     GetLiftProfile(string id)  => Require(LiftProfiles,     id, "LiftProfile");
        public EffectEntry     GetEffect(string id)       => Require(EffectsLibrary,   id, "EffectEntry");
        public StarChemistry   GetChemistry(string id)    => Require(StarChemistries,  id, "StarChemistry");
        public BehaviorModifier GetModifier(string id)   => Require(BehaviorModifiers, id, "BehaviorModifier");
        public EffectProperty  GetEffectProp(string id)   => Require(EffectProperties, id, "EffectProperty");
        public ColorSet        GetColorSet(string id)     => Require(ColorSets,        id, "ColorSet");
        public CaliberScale    GetCaliberScale(string key) => Require(CaliberScales,   key, "CaliberScale");
        public ShellTemplate   GetTemplate(string id)     => Require(ShellTemplates,   id, "ShellTemplate");
        public DeviceLayout    GetLayout(string id)       => Require(DeviceLayouts,    id, "DeviceLayout");
        public Shell           GetShell(string id)        => Require(ResolvedShells,   id, "ResolvedShell");

        // VFX prefab IDs return null rather than throwing — missing prefabs are
        // a rendering gap, not a physics error.
        public string GetEffectPrefabId(string effectType) =>
            VFX.effect_prefabs.TryGetValue(effectType, out var v) ? v : null;

        public string GetModifierPrefabId(string modifierRef) =>
            VFX.modifier_prefabs.TryGetValue(modifierRef, out var v) ? v : null;

        // ── Internals ──────────────────────────────────────────────────────

        T Read<T>(string filename)
        {
            var path = Path.Combine(Application.streamingAssetsPath, DATA_FOLDER, filename);
            if (!File.Exists(path))
                throw new FileNotFoundException($"[FireworkDataManager] Missing: {path}");

            var token = JToken.Parse(File.ReadAllText(path));
            StripDollarKeys(token);
            return token.ToObject<T>();
        }

        // The canonical JSON files embed "$comment" documentation strings as
        // siblings of real entries inside dictionary-typed objects (e.g.
        // caliber_scales.$comment). Newtonsoft would try to deserialize those
        // strings into CaliberScale/Composition/etc. and throw. Strip every
        // "$"-prefixed key recursively before typed deserialization.
        static void StripDollarKeys(JToken token)
        {
            if (token is JObject obj)
            {
                var doomed = new List<string>();
                foreach (var prop in obj.Properties())
                    if (prop.Name.StartsWith("$")) doomed.Add(prop.Name);
                foreach (var name in doomed)
                    obj.Remove(name);
                foreach (var prop in obj.Properties())
                    StripDollarKeys(prop.Value);
            }
            else if (token is JArray arr)
            {
                foreach (var item in arr)
                    StripDollarKeys(item);
            }
        }

        static V Require<K, V>(Dictionary<K, V> dict, K key, string typeName)
        {
            if (dict.TryGetValue(key, out var value)) return value;
            throw new KeyNotFoundException(
                $"[FireworkDataManager] {typeName} not found: '{key}'"
            );
        }
    }
}
