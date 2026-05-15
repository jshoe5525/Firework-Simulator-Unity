// DeviceLauncher.cs
// Ground-side launcher: fires a sequence of shells from a DeviceLayout's tubes.
//
// A DeviceLayout (loaded by FireworkDataManager from device_layouts.json) carries
// per-tube directional_vectors and ignition_delay_ms offsets. The launcher
// resolves the layout + a single ResolvedShell at fire time, then schedules one
// PhysicalShellInstance launch per tube on the layout's timeline.
//
// SETUP:
//   1. Place this component on a scene GameObject positioned at the device's
//      world location. transform.position is used as the spawn origin for every
//      shell in the device.
//   2. In the Inspector:
//        _layoutId   — key from device_layouts.json (e.g. "fan_shape_5_shot")
//        _shellId    — id of a Shell loaded from
//                      StreamingAssets/FireworkData/ResolvedShells/*.json
//        _shellPrefab — GameObject prefab for the in-flight shell. Mesh, trail,
//                      collider, etc. live on the prefab; this script attaches a
//                      PhysicalShellInstance at runtime if the prefab does not
//                      already carry one.
//        _shellParent (optional) — Transform that owns spawned shells in hierarchy.
//   3. Trigger from any source:
//        StartCoroutine(deviceLauncher.FireDevice());
//
// TIMING NOTE:
//   tube.ignition_delay_ms is an *absolute* offset from t=0 (per the schema
//   in device_layouts.json). The coroutine waits the delta between consecutive
//   tubes so the absolute schedule is preserved — e.g. tubes at [0, 120, 240]
//   ms fire at exactly those offsets, not 0/120/360 ms.

using System.Collections;
using FireworkSim.Data;
using UnityEngine;

namespace FireworkSim.Simulation
{
    [DisallowMultipleComponent]
    public class DeviceLauncher : MonoBehaviour
    {
        // ── Inspector ──────────────────────────────────────────────────────

        [Header("Data References")]
        [Tooltip("DeviceLayout key from device_layouts.json (e.g. 'fan_shape_5_shot').")]
        [SerializeField] string _layoutId;

        [Tooltip("ResolvedShell id from StreamingAssets/FireworkData/ResolvedShells/.")]
        [SerializeField] string _shellId;

        [Header("Spawning")]
        [Tooltip("Prefab instantiated per tube. PhysicalShellInstance is added at runtime if absent.")]
        [SerializeField] GameObject _shellPrefab;

        [Tooltip("Optional parent Transform for spawned shells. Leave null for scene root.")]
        [SerializeField] Transform _shellParent;

        // ─────────────────────────────────────────────────────────────────
        // Public API
        // ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// Fire the device. Resolves layout + shell from FireworkDataManager,
        /// then walks the layout's tubes in order, launching one shell per tube
        /// at the tube's scheduled ignition offset.
        /// </summary>
        /// <example>
        /// StartCoroutine(deviceLauncher.FireDevice());
        /// </example>
        public IEnumerator FireDevice()
        {
            var mgr = FireworkDataManager.Instance;
            if (mgr == null || !mgr.IsLoaded)
            {
                Debug.LogError("[DeviceLauncher] FireworkDataManager is not ready.");
                yield break;
            }

            if (_shellPrefab == null)
            {
                Debug.LogError("[DeviceLauncher] _shellPrefab is unassigned.");
                yield break;
            }

            DeviceLayout layout;
            Shell        shell;
            try
            {
                layout = mgr.GetLayout(_layoutId);
                shell  = mgr.GetShell(_shellId);
            }
            catch (System.Exception ex)
            {
                Debug.LogError($"[DeviceLauncher] Data lookup failed: {ex.Message}");
                yield break;
            }

            if (layout.tubes == null || layout.tubes.Count == 0)
            {
                Debug.LogWarning($"[DeviceLauncher] Layout '{_layoutId}' has no tubes.");
                yield break;
            }

            Debug.Log(
                $"[DeviceLauncher] Firing '{_layoutId}' with shell '{_shellId}' — " +
                $"{layout.tubes.Count} tubes."
            );

            // ignition_delay_ms is an absolute offset from t=0; wait the delta
            // between consecutive tubes so the absolute schedule is preserved.
            int previousDelayMs = 0;

            for (int i = 0; i < layout.tubes.Count; i++)
            {
                TubeData tube    = layout.tubes[i];
                int      deltaMs = tube.ignition_delay_ms - previousDelayMs;

                if (deltaMs > 0)
                    yield return new WaitForSeconds(deltaMs / 1000f);

                LaunchTube(tube, shell, i);
                previousDelayMs = tube.ignition_delay_ms;
            }
        }

        // ─────────────────────────────────────────────────────────────────
        // Internals
        // ─────────────────────────────────────────────────────────────────

        void LaunchTube(TubeData tube, Shell shell, int tubeIndex)
        {
            GameObject shellObj = Instantiate(
                _shellPrefab,
                transform.position,
                Quaternion.identity,
                _shellParent
            );
            shellObj.name = $"Shell_{shell.id}_tube{tubeIndex:00}";

            var instance = shellObj.GetComponent<PhysicalShellInstance>();
            if (instance == null)
                instance = shellObj.AddComponent<PhysicalShellInstance>();

            // Per-tube lift override: produce a shell copy carrying the substituted
            // lift_charge_ref so PhysicalShellInstance.ResolveMuzzleVelocity picks
            // up the new profile. The cached resolved shell is left untouched.
            // Note: fuse_logic was baked by the Python factory against the *original*
            // lift charge. When the override changes muzzle velocity dramatically
            // (e.g. high-mortar → ground_mine), the apogee-detection fallback in
            // PhysicalShellInstance.FixedUpdate still triggers the burst at the
            // actual apex — just earlier than the pre-baked fuse_delay_seconds.
            Shell shellForTube = shell;
            if (!string.IsNullOrEmpty(tube.override_lift_charge_ref)
                && tube.override_lift_charge_ref != shell.lift_charge_ref)
            {
                shellForTube = CloneWithLiftOverride(shell, tube.override_lift_charge_ref);
            }

            Vector3 launchDir = PhysicalShellInstance.ArrayToVector3(tube.directional_vector);
            instance.Initialise(shellForTube, launchDir);
        }

        static Shell CloneWithLiftOverride(Shell source, string newLiftRef) => new Shell
        {
            id                        = source.id,
            name                      = source.name,
            caliber_inches            = source.caliber_inches,
            shell_casing_weight_grams = source.shell_casing_weight_grams,
            break_type_ref            = source.break_type_ref,
            lift_charge_ref           = newLiftRef,
            star_layers               = source.star_layers,
            burn_duration_seconds     = source.burn_duration_seconds,
            payload_parameters        = source.payload_parameters,
            fuse_logic                = source.fuse_logic,
            burst_charge              = source.burst_charge,
            global_environment        = source.global_environment,
            modifier_refs             = source.modifier_refs,
            modifier_vfx              = source.modifier_vfx,
            _physics_metadata         = source._physics_metadata,
            _warnings                 = source._warnings,
        };
    }
}
