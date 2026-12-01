using System.IO;
using System.Xml;
using UnityEditor.Android;
using UnityEngine;

namespace WEG.W22.EditorTools
{
    /// <summary>
    /// Garante no APK a permissão de ler o mapa da sala do Quest (Space Setup), usada para ajustar a
    /// oficina ao ambiente real. Sem ela, a leitura falha sem erro aparente.
    /// </summary>
    public class W22AndroidManifestPatch : IPostGenerateGradleAndroidProject
    {
        const string AndroidNs = "http://schemas.android.com/apk/res/android";
        static readonly string[] Permissions = { "com.oculus.permission.USE_SCENE" };

        public int callbackOrder => 999;

        public void OnPostGenerateGradleAndroidProject(string path)
        {
            foreach (var candidate in new[]
            {
                Path.Combine(path, "src", "main", "AndroidManifest.xml"),
                Path.Combine(path, "..", "launcher", "src", "main", "AndroidManifest.xml"),
            })
            {
                if (!File.Exists(candidate)) continue;
                var doc = new XmlDocument();
                doc.Load(candidate);
                var manifest = doc.DocumentElement;
                if (manifest == null) continue;
                bool changed = false;
                foreach (var perm in Permissions)
                {
                    bool has = false;
                    foreach (XmlNode n in manifest.SelectNodes("uses-permission"))
                        if (n.Attributes?["android:name"]?.Value == perm) has = true;
                    if (has) continue;
                    var el = doc.CreateElement("uses-permission");
                    el.SetAttribute("name", AndroidNs, perm);
                    manifest.PrependChild(el);
                    changed = true;
                }
                if (changed)
                {
                    doc.Save(candidate);
                    Debug.Log($"[W22] Permissão do mapa da sala adicionada em {candidate}");
                }
                return; // basta no manifesto da biblioteca (é mesclado no APK)
            }
        }
    }
}
