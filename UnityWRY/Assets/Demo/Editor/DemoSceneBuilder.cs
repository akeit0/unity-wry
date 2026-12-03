using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityWry;

namespace UnityWryDemo.Editor
{
    /// <summary>Generates Assets/Demo/Demo.unity. Run from the menu or with `unity command`.</summary>
    public static class DemoSceneBuilder
    {
        public const string ScenePath = "Assets/Demo/Demo.unity";

        [MenuItem("Tools/UnityWRY/Rebuild Demo Scene")]
        public static void Build()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            Camera camera = Camera.main;
            camera.transform.SetPositionAndRotation(new Vector3(-1.2f, 3.2f, -8.5f), Quaternion.Euler(14f, 8f, 0f));
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.05f, 0.07f, 0.11f);
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.32f, 0.35f, 0.42f);

            GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            floor.name = "Floor";
            floor.transform.position = new Vector3(-0.5f, -0.25f, 0f);
            floor.transform.localScale = new Vector3(9f, 0.5f, 6f);

            GameObject core = GameObject.CreatePrimitive(PrimitiveType.Cube);
            core.name = "Core";
            core.transform.position = new Vector3(-0.5f, 1.4f, 0f);
            core.transform.localScale = Vector3.one * 1.6f;
            core.transform.rotation = Quaternion.Euler(35f, 0f, 45f);
            Object.DestroyImmediate(core.GetComponent<BoxCollider>());
            var kinematic = core.AddComponent<Rigidbody>();
            kinematic.isKinematic = true;
            core.AddComponent<BoxCollider>();

            var webViewObject = new GameObject("Web View");
            WebView webView = webViewObject.AddComponent<WebView>();
            webView.InitialUrl = "demo/index.html";
            webView.Layout = WebViewLayout.Normalized;
            webView.NormalizedRect = new Rect(0.58f, 0.03f, 0.40f, 0.94f);
            webView.Options.Transparent = true;
            webView.Options.BackgroundColor = new Color32(0, 0, 0, 0);

            const string materialPath = "Assets/Demo/Body.mat";
            var bodyMaterial = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
            if (bodyMaterial == null)
            {
                bodyMaterial = new Material(Shader.Find("Universal Render Pipeline/Lit")) { enableInstancing = true };
                bodyMaterial.SetFloat("_Smoothness", 0.7f);
                AssetDatabase.CreateAsset(bodyMaterial, materialPath);
            }

            core.GetComponent<Renderer>().sharedMaterial = bodyMaterial;

            new GameObject("Range Marker").AddComponent<RangeMarker>();

            var controller = new GameObject("Demo Controller").AddComponent<DemoController>();
            var serialized = new SerializedObject(controller);
            serialized.FindProperty("webView").objectReferenceValue = webView;
            serialized.FindProperty("core").objectReferenceValue = core.transform;
            serialized.FindProperty("bodyMaterial").objectReferenceValue = bodyMaterial;
            serialized.ApplyModifiedPropertiesWithoutUndo();

            EditorSceneManager.SaveScene(scene, ScenePath);
            var scenes = EditorBuildSettings.scenes.Where(s => s.path != ScenePath).ToList();
            scenes.Insert(0, new EditorBuildSettingsScene(ScenePath, true));
            EditorBuildSettings.scenes = scenes.ToArray();
            AssetDatabase.SaveAssets();
            Debug.Log($"[UnityWRY] Built {ScenePath} and made it the first scene in the build.");
        }
    }
}
