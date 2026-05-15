#if UNITY_EDITOR
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace FireworkSim.Factory
{
    public static class ShellGenerator
    {
        [MenuItem("Firework Sim/Generate Test Shell")]
        public static void GenerateTestShell()
        {
            string scriptPath = Path.Combine(
                Application.dataPath, "Scripts", "Factory", "shell_factory.py");

            if (!File.Exists(scriptPath))
            {
                Debug.LogError($"ShellGenerator: shell_factory.py not found at:\n{scriptPath}");
                return;
            }

            if (RunPythonScript(scriptPath))
                AssetDatabase.Refresh();
        }

        private static bool RunPythonScript(string scriptPath)
        {
            string[] interpreters = { "python", "python3" };

            foreach (string interpreter in interpreters)
            {
                var psi = new ProcessStartInfo
                {
                    FileName               = interpreter,
                    Arguments              = $"\"{scriptPath}\" --generate-test",
                    UseShellExecute        = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                    CreateNoWindow         = true,
                };

                try
                {
                    using (var process = Process.Start(psi))
                    {
                        if (process == null)
                            continue;

                        process.WaitForExit();

                        string stdout = process.StandardOutput.ReadToEnd().Trim();
                        string stderr = process.StandardError.ReadToEnd().Trim();

                        if (process.ExitCode == 0)
                        {
                            Debug.Log($"ShellGenerator: {stdout}");
                            return true;
                        }

                        Debug.LogError(
                            $"ShellGenerator: Python exited with code {process.ExitCode}.\n{stderr}");
                        return false;
                    }
                }
                catch (System.Exception)
                {
                    // Interpreter not on PATH — try next candidate.
                }
            }

            Debug.LogError(
                "ShellGenerator: Could not find 'python' or 'python3'. " +
                "Ensure Python 3 is installed and available on your PATH.");
            return false;
        }
    }
}
#endif
