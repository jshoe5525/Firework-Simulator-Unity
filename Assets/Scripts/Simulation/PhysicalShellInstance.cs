// PhysicalShellInstance.cs
// Attach to every firework shell GameObject that is currently in the air.
//
// Call Initialise() immediately after Instantiate() to hand the shell its
// resolved data. All motion is integrated manually in FixedUpdate — there is
// no Rigidbody on this object, making the simulation fully deterministic
// regardless of Unity's physics solver frame ordering.
//
// Burst conditions (from shell.fuse_logic.primary_trigger):
//   "apogee"    — fires when the shell's Y-velocity drops to zero (shell starts
//                 falling). The factory's fuse_delay_seconds is the drag-corrected
//                 apogee time and acts as a hard fallback timer.
//   "tube_exit" — fires 50 ms after launch (mine effect; no altitude target).

using System;
using System.Collections.Generic;
using FireworkSim.Data;
using UnityEngine;

namespace FireworkSim.Simulation
{
    [DisallowMultipleComponent]
    public class PhysicalShellInstance : MonoBehaviour
    {
        // ── Inspector: identity (populated in Start, read-only thereafter) ─

        [Header("Shell Identity")]
        [SerializeField] string _shellId;
        [SerializeField] string _breakTypeRef;
        [SerializeField] float  _caliberInches;

        [Header("Fuse")]
        [SerializeField] string _fusePrimaryTrigger;
        [SerializeField] float  _fuseDelaySeconds;
        [SerializeField] float  _estimatedApogeeMeters;
        [SerializeField] float  _muzzleVelocityMps;

        [Header("Environment Snapshot")]
        [SerializeField] float   _gravityMps2;
        [SerializeField] Vector3 _wind;

        // ── Inspector: live kinematic state ──────────────────────────────
        // Public so external debug tools (e.g. a trajectory gizmo) can read them.

        [Header("Kinematic State  [live]")]
        public Vector3 Velocity;
        public float   ElapsedSeconds;
        public bool    HasBurst;

        // ── Private: data reference set by Initialise() ───────────────────

        Shell   _shell;
        Vector3 _launchDirection;

        /// <summary>Resolved shell data — readable by FireworkVFXBridge at burst time.</summary>
        public Shell ShellData => _shell;

        // ─────────────────────────────────────────────────────────────────
        // Public API
        // ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// Must be called once, immediately after Instantiate(), before this
        /// component's Start() fires.
        /// </summary>
        /// <param name="shell">
        /// Resolved Shell object — either loaded from StreamingAssets/FireworkData/
        /// ResolvedShells/ by FireworkDataManager, or produced in-memory by a
        /// future C# shell assembler.
        /// </param>
        /// <param name="launchDirection">
        /// Normalised muzzle direction in world space. Defaults to Vector3.up for
        /// standard vertical launches. Pass the directional_vector from TubeData
        /// (converted via ArrayToVector3) when firing from a DeviceLayout.
        /// </param>
        public void Initialise(Shell shell, Vector3 launchDirection = default)
        {
            _shell           = shell ?? throw new ArgumentNullException(nameof(shell));
            _launchDirection = (launchDirection == default ? Vector3.up : launchDirection).normalized;
        }

        // ─────────────────────────────────────────────────────────────────
        // Unity lifecycle
        // ─────────────────────────────────────────────────────────────────

        void Start()
        {
            if (_shell == null)
            {
                Debug.LogError("[PhysicalShellInstance] Initialise() was not called before Start(). Disabling component.");
                enabled = false;
                return;
            }

            // ── 1. Cache identity fields for Inspector visibility ──────
            _shellId       = _shell.id;
            _breakTypeRef  = _shell.break_type_ref;
            _caliberInches = _shell.caliber_inches;

            // ── 2. Read fuse logic ─────────────────────────────────────
            FuseLogic fuse       = _shell.fuse_logic;
            _fusePrimaryTrigger  = fuse.primary_trigger;
            _fuseDelaySeconds    = fuse.fuse_delay_seconds;
            _estimatedApogeeMeters = fuse.estimated_apogee_altitude_meters;

            // Mines use tube_exit — no altitude target. A 50 ms delay lets the
            // shell clear the tube geometry before the burst particle system spawns.
            if (_fusePrimaryTrigger == "tube_exit")
                _fuseDelaySeconds = 0.05f;

            // ── 3. Unpack environment snapshot ─────────────────────────
            // Each resolved shell carries a global_environment snapshot taken at
            // factory assembly time so shells baked under different conditions
            // behave independently of the current runtime environment settings.
            GlobalEnvironment env = _shell.global_environment;
            _gravityMps2 = env.gravity_m_s2;

            float[] w = env.wind_velocity_mps;
            _wind = (w != null && w.Length == 3) ? new Vector3(w[0], w[1], w[2]) : Vector3.zero;

            // ── 4. Resolve muzzle velocity and set initial velocity ────
            _muzzleVelocityMps = ResolveMuzzleVelocity(_shell);
            Velocity           = _launchDirection * _muzzleVelocityMps;

            Debug.Log(
                $"[PhysicalShellInstance] Launched — " +
                $"id={_shellId} | break={_breakTypeRef} | caliber={_caliberInches}\" | " +
                $"v₀={_muzzleVelocityMps:F1} m/s along {_launchDirection:F2} | " +
                $"trigger={_fusePrimaryTrigger} | fuse={_fuseDelaySeconds:F2}s | " +
                $"apogee≈{_estimatedApogeeMeters:F1}m | wind={_wind:F2}"
            );
        }

        // ─────────────────────────────────────────────────────────────────
        // Kinematic movement loop
        // ─────────────────────────────────────────────────────────────────

        void FixedUpdate()
        {
            if (HasBurst) return;

            float dt = Time.fixedDeltaTime;
            ElapsedSeconds += dt;

            // Gravity — constant deceleration along -Y each tick.
            Velocity.y -= _gravityMps2 * dt;

            // Position integration — kinematic, solver-independent.
            // Wind is a constant ambient air velocity (m/s) that drifts the shell
            // laterally at a steady rate regardless of the shell's own velocity.
            transform.position += (Velocity + _wind) * dt;

            // ── Fuse evaluation ────────────────────────────────────────

            // Primary trigger: apogee — shell Y-velocity crosses zero (falling).
            // Note: in this drag-free kinematic model the no-drag apogee arrives
            // later than the drag-corrected fuse_delay_seconds, so the timer
            // fallback will typically fire first for standard shells. Apogee
            // detection acts as a safety catch for unusually fast-rising shells.
            bool apogeeDetected = _fusePrimaryTrigger == "apogee" && Velocity.y <= 0f;

            // Fallback / sole trigger: hard timer. Always active.
            bool timerFired = ElapsedSeconds >= _fuseDelaySeconds;

            if (apogeeDetected || timerFired)
                TriggerBurst();
        }

        // ─────────────────────────────────────────────────────────────────
        // Burst
        // ─────────────────────────────────────────────────────────────────

        void TriggerBurst()
        {
            if (HasBurst) return;
            HasBurst = true;

            string triggerSource = (Velocity.y <= 0f && _fusePrimaryTrigger == "apogee")
                ? "apogee" : "timer";

            Debug.Log(
                $"[PhysicalShellInstance] BURST — " +
                $"id={_shellId} | pos={transform.position:F1} | " +
                $"elapsed={ElapsedSeconds:F3}s | source={triggerSource}"
            );

            // Delegate star spawning to FireworkVFXBridge if it's in the scene.
            var bridge = FireworkVFXBridge.Instance;
            if (bridge != null)
                bridge.SpawnBurst(this);

            // ── TODO: Apply post-ejection behavior modifiers ───────────
            // modifier_refs lists which modifiers (crossette, fish, etc.) are active.
            // modifier_vfx maps each ref to its VFX prefab ID.
            //
            // foreach (string modRef in _shell.modifier_refs ?? new List<string>())
            // {
            //     BehaviorModifier mod = FireworkDataManager.Instance.GetModifier(modRef);
            //     string prefabId      = _shell.modifier_vfx?.GetValueOrDefault(modRef)
            //         ?? FireworkDataManager.Instance.GetModifierPrefabId(modRef);
            // }

            // ── TODO: Hand off to BurstManager and clean up ────────────
            // BurstManager.Instance.OnShellBurst(this, _shell);
            // Destroy(gameObject);
        }

        // ─────────────────────────────────────────────────────────────────
        // Helpers
        // ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// Resolve the muzzle velocity for this shell, in priority order:
        ///   1. FireworkDataManager.LiftProfiles[shell.lift_charge_ref] — authoritative.
        ///   2. Back-compute from fuse_logic (v = 2h / t) — when manager is unavailable.
        ///   3. 38 m/s hard default (ground_mine profile baseline).
        /// </summary>
        static float ResolveMuzzleVelocity(Shell shell)
        {
            var mgr = FireworkDataManager.Instance;
            if (mgr != null && mgr.IsLoaded)
            {
                try
                {
                    return mgr.GetLiftProfile(shell.lift_charge_ref).muzzle_velocity_mps;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning(
                        $"[PhysicalShellInstance] LiftProfile lookup failed for " +
                        $"'{shell.lift_charge_ref}': {ex.Message}. Falling back to fuse_logic derivation."
                    );
                }
            }

            // Back-compute from fuse_logic.
            // Factory relation: t_apogee = v / a_eff, h_apogee = v² / (2 * a_eff)
            // → v = 2 * h_apogee / t_apogee
            FuseLogic fuse = shell.fuse_logic;
            if (fuse.primary_trigger != "tube_exit"
                && fuse.fuse_delay_seconds > 0f
                && fuse.estimated_apogee_altitude_meters > 0f)
            {
                float derived = 2f * fuse.estimated_apogee_altitude_meters / fuse.fuse_delay_seconds;
                Debug.LogWarning(
                    $"[PhysicalShellInstance] Using derived muzzle velocity: {derived:F1} m/s."
                );
                return derived;
            }

            Debug.LogWarning("[PhysicalShellInstance] Could not derive muzzle velocity; defaulting to 38 m/s.");
            return 38f;
        }

        /// <summary>
        /// Convenience: convert a float[3] directional_vector from TubeData into a
        /// Unity Vector3. Use when passing TubeData.directional_vector to Initialise().
        /// </summary>
        public static Vector3 ArrayToVector3(float[] arr) =>
            (arr != null && arr.Length == 3) ? new Vector3(arr[0], arr[1], arr[2]) : Vector3.up;
    }
}
