// FireworkVFXBridge.cs
// Singleton bridge between the kinematic physics simulation and Unity's VFX layer.
//
// Call SpawnBurst(shellInstance) from TriggerBurst() (or BurstManager) after a
// PhysicalShellInstance fires. The bridge reads the shell's physics metadata to
// derive per-star ejection velocities, uses the shell's break_type_ref to select
// a spatial distribution algorithm, then instantiates one VFX prefab per star.
//
// SETUP:
//   1. Add this component to a persistent scene GameObject (same one as
//      FireworkDataManager, or its own).
//   2. In the Inspector, populate _prefabBindings with (prefabId → GameObject)
//      pairs for every prefab ID used in vfx_registry.json.
//      prefabId keys must match the strings in vfx_registry.json exactly
//      (e.g. "vfx_star_solid_continuous_v1").
//   3. Optionally assign _starParent to a Transform that will own all spawned
//      star objects in the hierarchy.
//
// VFX PREFABS:
//   Any MonoBehaviour on a star prefab that implements IStarVFXReceiver will
//   have OnStarSpawned() called immediately after instantiation, receiving a
//   StarSpawnData struct with full physics and chemistry context.
//   Prefabs that carry a Rigidbody will also have rb.velocity set automatically.

using System;
using System.Collections.Generic;
using FireworkSim.Data;
using UnityEngine;

namespace FireworkSim.Simulation
{
    // ──────────────────────────────────────────────────────────────────────────
    // Public contracts for VFX prefabs
    // ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Implement on any MonoBehaviour attached to a star VFX prefab to receive
    /// physics-derived data at the moment the star is spawned.
    /// </summary>
    public interface IStarVFXReceiver
    {
        void OnStarSpawned(StarSpawnData data);
    }

    /// <summary>
    /// Immutable per-star context passed to IStarVFXReceiver.OnStarSpawned().
    /// </summary>
    public readonly struct StarSpawnData
    {
        public readonly Vector3 BurstPosition;
        public readonly Vector3 EjectionVelocity;
        public readonly Color   StarColor;
        public readonly float   BurnDurationSeconds;
        public readonly float   LuminanceCandela;
        public readonly float   SmokeCoefficient;
        public readonly string  EffectType;
        public readonly string  ChemistryRef;

        public StarSpawnData(
            Vector3 burstPosition,
            Vector3 ejectionVelocity,
            Color   starColor,
            float   burnDurationSeconds,
            float   luminanceCandela,
            float   smokeCoefficient,
            string  effectType,
            string  chemistryRef)
        {
            BurstPosition       = burstPosition;
            EjectionVelocity    = ejectionVelocity;
            StarColor           = starColor;
            BurnDurationSeconds = burnDurationSeconds;
            LuminanceCandela    = luminanceCandela;
            SmokeCoefficient    = smokeCoefficient;
            EffectType          = effectType;
            ChemistryRef        = chemistryRef;
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // FireworkVFXBridge
    // ──────────────────────────────────────────────────────────────────────────

    [DisallowMultipleComponent]
    public class FireworkVFXBridge : MonoBehaviour
    {
        // ── Singleton ──────────────────────────────────────────────────────
        public static FireworkVFXBridge Instance { get; private set; }

        // ── Inspector ──────────────────────────────────────────────────────

        [Serializable]
        public class PrefabBinding
        {
            [Tooltip("Exact prefab ID from vfx_registry.json, e.g. 'vfx_star_solid_continuous_v1'")]
            public string     prefabId;
            public GameObject prefab;
        }

        [Header("VFX Prefab Registry")]
        [SerializeField] List<PrefabBinding> _prefabBindings = new List<PrefabBinding>();

        [Header("Spawning")]
        [Tooltip("Scales base_force^(1/3) to arrive at ejection speed in m/s. Tune visually. Default 5.0.")]
        [SerializeField] float     _ejectionSpeedScale = 5.0f;
        [Tooltip("Optional parent Transform for spawned star objects. Leave null to use scene root.")]
        [SerializeField] Transform _starParent;

        // ── Runtime ────────────────────────────────────────────────────────
        Dictionary<string, GameObject> _prefabMap;

        // ── Lifecycle ──────────────────────────────────────────────────────

        void Awake()
        {
            if (Instance != null) { Destroy(gameObject); return; }
            Instance = this;
            DontDestroyOnLoad(gameObject);

            _prefabMap = new Dictionary<string, GameObject>(_prefabBindings.Count);
            foreach (var b in _prefabBindings)
                if (!string.IsNullOrEmpty(b.prefabId) && b.prefab != null)
                    _prefabMap[b.prefabId] = b.prefab;
        }

        // ── Public API ─────────────────────────────────────────────────────

        /// <summary>
        /// Spawn the full star burst for the given shell. Call from
        /// PhysicalShellInstance.TriggerBurst() or BurstManager.
        /// </summary>
        public void SpawnBurst(PhysicalShellInstance shellInstance)
        {
            Shell shell = shellInstance.ShellData;
            if (shell == null)
            {
                Debug.LogError("[FireworkVFXBridge] SpawnBurst called with null ShellData.");
                return;
            }

            var mgr = FireworkDataManager.Instance;
            if (mgr == null || !mgr.IsLoaded)
            {
                Debug.LogError("[FireworkVFXBridge] FireworkDataManager is not ready.");
                return;
            }

            PhysicsMetadata meta = shell._physics_metadata;
            if (meta == null)
            {
                Debug.LogError($"[FireworkVFXBridge] Shell '{shell.id}' is missing _physics_metadata.");
                return;
            }

            // Resolve break_type → effect entry → physics profile.
            EffectEntry    effectEntry = null;
            PhysicsProfile profile     = null;
            string         distModel   = "spherical_uniform";

            try
            {
                effectEntry = mgr.GetEffect(shell.break_type_ref);
                profile     = mgr.GetProfile(effectEntry.physics_profile_id);
                distModel   = effectEntry.spatial_distribution_model;
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"[FireworkVFXBridge] Profile lookup failed for break_type '{shell.break_type_ref}': " +
                    $"{ex.Message}. Using standard_burst defaults."
                );
                profile = new PhysicsProfile
                {
                    velocity_multiplier           = 1.0f,
                    drag_coefficient_multiplier   = 1.0f,
                    gravity_scale_multiplier      = 1.0f
                };
            }

            // Ejection speed: F^(1/3) × scale × velocity_multiplier.
            // F ∝ caliber³  →  F^(1/3) ∝ caliber ∝ burst_radius,
            // so the formula naturally scales ejection speed with shell size.
            float ejectionSpeed = Mathf.Pow(meta.base_force_newtons, 1f / 3f)
                                  * _ejectionSpeedScale
                                  * profile.velocity_multiplier;

            // Deterministic RNG — same shell id always produces the same burst pattern.
            var rng = new System.Random(shell.id.GetHashCode());

            Vector3 burstPos = shellInstance.transform.position;

            foreach (StarLayer layer in shell.star_layers)
            {
                int starCount = Mathf.RoundToInt(meta.star_count * (layer.ratio / 100f));
                if (starCount <= 0) continue;

                // Prefab lookup: factory-injected ID first, VFX registry fallback second.
                string prefabId = layer.vfx_prefab_id
                    ?? mgr.GetEffectPrefabId(layer.effect_type);

                GameObject prefab = ResolvePrefab(prefabId, layer.effect_type);
                if (prefab == null)
                {
                    Debug.LogWarning(
                        $"[FireworkVFXBridge] No prefab bound for " +
                        $"effect_type='{layer.effect_type}' (prefabId='{prefabId}'). Skipping layer."
                    );
                    continue;
                }

                Color starColor = Color.white;
                if (layer.color_sequence != null && layer.color_sequence.Length > 0)
                    ColorUtility.TryParseHtmlString(layer.color_sequence[0], out starColor);

                float luminanceCandela = 0f;
                float smokeCoefficient = 0f;
                if (!string.IsNullOrEmpty(layer.chemistry_ref))
                {
                    try
                    {
                        StarChemistry chem = mgr.GetChemistry(layer.chemistry_ref);
                        luminanceCandela   = chem.luminosity_candela;
                        smokeCoefficient   = chem.smoke_coefficient;
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[FireworkVFXBridge] Chemistry '{layer.chemistry_ref}': {ex.Message}");
                    }
                }

                Vector3[] directions = GenerateDirections(distModel, starCount, rng);

                for (int i = 0; i < directions.Length; i++)
                {
                    Vector3    vel  = directions[i] * ejectionSpeed;
                    GameObject star = Instantiate(prefab, burstPos, Quaternion.identity, _starParent);

                    var rb = star.GetComponent<Rigidbody>();
                    if (rb != null) rb.linearVelocity = vel;

                    var receiver = star.GetComponent<IStarVFXReceiver>();
                    if (receiver != null)
                    {
                        receiver.OnStarSpawned(new StarSpawnData(
                            burstPos,
                            vel,
                            starColor,
                            shell.burn_duration_seconds,
                            luminanceCandela,
                            smokeCoefficient,
                            layer.effect_type,
                            layer.chemistry_ref
                        ));
                    }
                }
            }
        }

        // ── Prefab resolution ──────────────────────────────────────────────

        GameObject ResolvePrefab(string prefabId, string effectType)
        {
            if (!string.IsNullOrEmpty(prefabId) && _prefabMap.TryGetValue(prefabId, out var p))
                return p;
            if (!string.IsNullOrEmpty(effectType) && _prefabMap.TryGetValue(effectType, out var q))
                return q;
            return null;
        }

        // ── Spatial distribution dispatcher ───────────────────────────────

        Vector3[] GenerateDirections(string model, int count, System.Random rng)
        {
            switch (model)
            {
                case "spherical_uniform":
                case "spherical_trailing":   // trailing is a rendering property, not a direction one
                    return FibonacciSphere(count);

                case "toroidal_planar":
                    return ToroidalPlanar(count, rng);

                case "cascade_gravity_dominant":
                    return CascadeGravityDominant(count, rng);

                case "cascade_vertical_dense":
                    return CascadeVerticalDense(count, rng);

                case "axial_single":
                    return AxialSingle(count);

                case "radial_arboreal":
                    return RadialArboreal(count, rng);

                case "conical_upward":
                    return ConicalUpward(count, rng);

                case "cascade_directional":
                    return CascadeDirectional(count, rng);

                case "irregular_clustered":
                    return IrregularClustered(count, rng);

                case "sequential_axial":
                    // Device-layout sequencing model — not valid as a burst direction algorithm.
                    Debug.LogWarning(
                        "[FireworkVFXBridge] 'sequential_axial' is a device-layout model, not a " +
                        "burst distribution. Falling back to spherical_uniform."
                    );
                    return FibonacciSphere(count);

                default:
                    Debug.LogWarning(
                        $"[FireworkVFXBridge] Unknown distribution model '{model}'. " +
                        "Falling back to spherical_uniform."
                    );
                    return FibonacciSphere(count);
            }
        }

        // ── Algorithm implementations ──────────────────────────────────────
        // All methods return normalised unit-vectors. RNG is caller-controlled
        // so every shell always produces the same pattern (deterministic seeding).

        // Fibonacci sphere — uniform coverage of the full unit sphere.
        // Uses the golden angle to space n points with minimal clustering.
        static Vector3[] FibonacciSphere(int n)
        {
            const float GOLDEN_ANGLE = Mathf.PI * (3f - 2.2360679f);   // π(3 − √5) ≈ 2.400 rad
            var dirs = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                float t     = (float)i / n;
                float y     = 1f - 2f * t;
                float r     = Mathf.Sqrt(Mathf.Max(0f, 1f - y * y));
                float theta = GOLDEN_ANGLE * i;
                dirs[i] = new Vector3(r * Mathf.Cos(theta), y, r * Mathf.Sin(theta));
            }
            return dirs;
        }

        // Toroidal planar — equatorial ring ±12° vertical tolerance.
        // Ring shells: stars confined to a flat geometric circle.
        static Vector3[] ToroidalPlanar(int n, System.Random rng)
        {
            const float HALF_THICKNESS_RAD = 0.209f;   // ±12°
            var dirs = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                float az  = (float)(rng.NextDouble() * 2.0 * Math.PI);
                float el  = (float)((rng.NextDouble() * 2.0 - 1.0) * HALF_THICKNESS_RAD);
                float cos = Mathf.Cos(el);
                dirs[i]   = new Vector3(cos * Mathf.Cos(az), Mathf.Sin(el), cos * Mathf.Sin(az));
            }
            return dirs;
        }

        // Cascade gravity dominant — full sphere with upper-hemisphere rejection bias.
        // Willow / brocade: stars arc steeply downward in long drooping tails.
        static Vector3[] CascadeGravityDominant(int n, System.Random rng)
        {
            var dirs = new Vector3[n];
            int filled = 0;
            while (filled < n)
            {
                float x     = (float)(rng.NextDouble() * 2.0 - 1.0);
                float y     = (float)(rng.NextDouble() * 2.0 - 1.0);
                float z     = (float)(rng.NextDouble() * 2.0 - 1.0);
                float lenSq = x * x + y * y + z * z;
                if (lenSq < 0.001f || lenSq > 1f) continue;

                var dir     = new Vector3(x, y, z) / Mathf.Sqrt(lenSq);
                float accept = dir.y < 0f ? 1.0f : 0.4f;   // downward-weighted: 2.5× more likely
                if (rng.NextDouble() < accept)
                    dirs[filled++] = dir;
            }
            return dirs;
        }

        // Cascade vertical dense — tight downward cone, ≤40° from −Y.
        // Kamuro: dense curtain of short falling cascades.
        static Vector3[] CascadeVerticalDense(int n, System.Random rng)
        {
            const float HALF_ANGLE_RAD = 40f * Mathf.Deg2Rad;
            float cosMax = Mathf.Cos(HALF_ANGLE_RAD);
            var   dirs   = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                float cos = (float)(cosMax + rng.NextDouble() * (1.0 - cosMax));
                float phi = (float)(rng.NextDouble() * 2.0 * Math.PI);
                float sin = Mathf.Sqrt(Mathf.Max(0f, 1f - cos * cos));
                dirs[i]   = new Vector3(sin * Mathf.Cos(phi), -cos, sin * Mathf.Sin(phi));
            }
            return dirs;
        }

        // Axial single — all stars directed straight up.
        // Comet: single dense projectile on a near-ballistic arc.
        static Vector3[] AxialSingle(int n)
        {
            var dirs = new Vector3[n];
            for (int i = 0; i < n; i++) dirs[i] = Vector3.up;
            return dirs;
        }

        // Radial arboreal — branching clusters across the upper hemisphere.
        // Palm: six branch axes lean outward from vertical, stars spread around each.
        static Vector3[] RadialArboreal(int n, System.Random rng)
        {
            const int   BRANCHES   = 6;
            const float TILT_RAD   = 50f * Mathf.Deg2Rad;   // branch lean from +Y
            const float SPREAD_DEG = 55f;                    // star scatter half-angle per branch

            var branchAxes = new Vector3[BRANCHES];
            for (int b = 0; b < BRANCHES; b++)
            {
                float phi = 2f * Mathf.PI * b / BRANCHES;
                branchAxes[b] = new Vector3(
                    Mathf.Sin(TILT_RAD) * Mathf.Cos(phi),
                    Mathf.Cos(TILT_RAD),
                    Mathf.Sin(TILT_RAD) * Mathf.Sin(phi)).normalized;
            }

            var dirs = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                Vector3 axis   = branchAxes[i % BRANCHES];
                float   spread = (float)(rng.NextDouble() * SPREAD_DEG);
                dirs[i] = (Quaternion.AngleAxis(spread, RandomPerp(axis, rng)) * axis).normalized;
            }
            return dirs;
        }

        // Conical upward — cone around +Y, ≤35° from vertical.
        // Mine / ground burst: stars fan upward in a wide arc.
        static Vector3[] ConicalUpward(int n, System.Random rng)
        {
            const float HALF_ANGLE_RAD = 35f * Mathf.Deg2Rad;
            float cosMax = Mathf.Cos(HALF_ANGLE_RAD);
            var   dirs   = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                float cos = (float)(cosMax + rng.NextDouble() * (1.0 - cosMax));
                float phi = (float)(rng.NextDouble() * 2.0 * Math.PI);
                float sin = Mathf.Sqrt(Mathf.Max(0f, 1f - cos * cos));
                dirs[i]   = new Vector3(sin * Mathf.Cos(phi), cos, sin * Mathf.Sin(phi));
            }
            return dirs;
        }

        // Cascade directional — downward hemisphere biased toward +X world axis.
        // Waterfall: stars stream away from a dominant horizontal direction.
        // The primary axis defaults to world +X; adjust to match wind or stage orientation at runtime.
        static Vector3[] CascadeDirectional(int n, System.Random rng)
        {
            const float HORIZONTAL_BIAS = 0.7f;   // 0 = hemisphere uniform, 1 = fully toward primary
            const float MAX_DOWN_FRAC   = 0.5f;   // maximum downward Y component magnitude
            var primary = (Vector3.right + Vector3.down * 0.4f).normalized;

            var dirs = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                float az  = (float)(rng.NextDouble() * 2.0 * Math.PI);
                float y   = -(float)(rng.NextDouble() * MAX_DOWN_FRAC);
                float r   = Mathf.Sqrt(Mathf.Max(0f, 1f - y * y));
                var   raw = new Vector3(r * Mathf.Cos(az), y, r * Mathf.Sin(az)).normalized;
                dirs[i]   = Vector3.Slerp(raw, primary, HORIZONTAL_BIAS * (float)rng.NextDouble()).normalized;
            }
            return dirs;
        }

        // Irregular clustered — stars scatter around randomly-seeded cluster centers.
        // Horsetail: asymmetric hanging tufts with no global symmetry.
        static Vector3[] IrregularClustered(int n, System.Random rng)
        {
            const int   CLUSTERS      = 5;
            const float SPREAD_DEG    = 25f;

            var centers = new Vector3[CLUSTERS];
            for (int c = 0; c < CLUSTERS; c++)
            {
                float u   = (float)(rng.NextDouble() * 2.0 - 1.0);
                float phi = (float)(rng.NextDouble() * 2.0 * Math.PI);
                float r   = Mathf.Sqrt(Mathf.Max(0f, 1f - u * u));
                centers[c] = new Vector3(r * Mathf.Cos(phi), u, r * Mathf.Sin(phi)).normalized;
            }

            var dirs = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                Vector3 center = centers[i % CLUSTERS];
                float   spread = (float)(rng.NextDouble() * SPREAD_DEG);
                dirs[i] = (Quaternion.AngleAxis(spread, RandomPerp(center, rng)) * center).normalized;
            }
            return dirs;
        }

        // ── Utility ────────────────────────────────────────────────────────

        // Returns a unit vector perpendicular to dir, rotated by a random angle around dir.
        static Vector3 RandomPerp(Vector3 dir, System.Random rng)
        {
            Vector3 arb  = Mathf.Abs(dir.y) < 0.9f ? Vector3.up : Vector3.right;
            Vector3 perp = Vector3.Cross(dir, arb).normalized;
            float   ang  = (float)(rng.NextDouble() * 360.0);
            return Quaternion.AngleAxis(ang, dir) * perp;
        }
    }
}
