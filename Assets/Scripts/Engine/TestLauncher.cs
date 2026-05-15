// TestLauncher.cs
// Quick in-editor play-mode test: fires the first ResolvedShell found in
// StreamingAssets/FireworkData/ResolvedShells/ using a one-tube vertical launch.
//
// SETUP:
//   1. Run DataLab/shell_factory.py to generate at least one resolved shell JSON,
//      then place it in Assets/StreamingAssets/FireworkData/ResolvedShells/.
//   2. Add FireworkDataManager and FireworkVFXBridge components to a persistent
//      GameObject in your scene (e.g. "GameManager").
//   3. Wire up at least one PrefabBinding in FireworkVFXBridge's Inspector
//      (prefabId = "vfx_star_solid_continuous_v1", prefab = any visible prefab).
//   4. Add this component to any GameObject, then call Fire() from a Button or
//      right-click the component → "Fire Test Shell" in the context menu.

using UnityEngine;
using FireworkSim.Data;
using FireworkSim.Simulation;

namespace FireworkSim.Engine
{
    public class TestLauncher : MonoBehaviour
    {
        [Tooltip("Prefab instantiated per shell. PhysicalShellInstance is added at runtime if absent.")]
        [SerializeField] GameObject _shellPrefab;

        [Tooltip("Shell id to fire. Leave blank to fire the first available ResolvedShell.")]
        [SerializeField] string _shellId;

        [ContextMenu("Fire Test Shell")]
        public void Fire()
        {
            var mgr = FireworkDataManager.Instance;
            if (mgr == null || !mgr.IsLoaded)
            {
                Debug.LogError("[TestLauncher] FireworkDataManager is not ready. Enter Play Mode first.");
                return;
            }

            if (_shellPrefab == null)
            {
                Debug.LogError("[TestLauncher] _shellPrefab is unassigned. Assign a shell prefab in the Inspector.");
                return;
            }

            Shell shell = ResolveShell(mgr);
            if (shell == null) return;

            GameObject shellObj = Instantiate(_shellPrefab, transform.position, Quaternion.identity);
            shellObj.name = $"TestShell_{shell.id}";

            var instance = shellObj.GetComponent<PhysicalShellInstance>();
            if (instance == null)
                instance = shellObj.AddComponent<PhysicalShellInstance>();

            instance.Initialise(shell, Vector3.up);
            Debug.Log($"[TestLauncher] Fired '{shell.id}' — {shell.caliber_inches}\" {shell.break_type_ref}");
        }

        Shell ResolveShell(FireworkDataManager mgr)
        {
            if (!string.IsNullOrEmpty(_shellId))
            {
                try   { return mgr.GetShell(_shellId); }
                catch { Debug.LogError($"[TestLauncher] Shell id '{_shellId}' not found in ResolvedShells."); return null; }
            }

            foreach (var kv in mgr.ResolvedShells)
                return kv.Value;

            Debug.LogError(
                "[TestLauncher] No ResolvedShells loaded. " +
                "Run DataLab/shell_factory.py and place output JSON in " +
                "Assets/StreamingAssets/FireworkData/ResolvedShells/.");
            return null;
        }
    }
}
