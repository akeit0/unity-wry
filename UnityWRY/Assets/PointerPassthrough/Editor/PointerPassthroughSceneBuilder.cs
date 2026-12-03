using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityWry;

namespace UnityWryDemo.Editor
{
    public static class PointerPassthroughSceneBuilder
    {
        public const string ScenePath = "Assets/PointerPassthrough/PointerPassthrough.unity";

        [MenuItem("Tools/UnityWRY/Rebuild Pointer Passthrough Scene")]
        public static void Build()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var camera = new GameObject("Main Camera").AddComponent<Camera>();
            camera.tag = "MainCamera";
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color32(9, 23, 34, 255);
            camera.orthographic = true;
            camera.orthographicSize = 4.2f;
            camera.transform.SetPositionAndRotation(new Vector3(0, 3.6f, -9.3f), Quaternion.Euler(20, 0, 0));

            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(.35f, .45f, .56f);
            var lamp = new GameObject("Key Light").AddComponent<Light>();
            lamp.type = LightType.Directional;
            lamp.transform.rotation = Quaternion.Euler(38, -36, 0);
            lamp.color = new Color(1f, .93f, .82f);
            lamp.intensity = 1.65f;
            lamp.shadows = LightShadows.Soft;

            var stage = new GameObject("Unity target stage").transform;
            stage.position = camera.ViewportToWorldPoint(new Vector3(.30f, .46f, 10f));
            var plinth = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            plinth.name = "Plinth";
            plinth.transform.SetParent(stage, false);
            plinth.transform.localPosition = Vector3.down * 1.09f;
            plinth.transform.localScale = new Vector3(2.65f, .15f, 2.65f);
            plinth.GetComponent<Renderer>().sharedMaterial =
                AssetDatabase.LoadAssetAtPath<Material>("Assets/WorldSpaceWebView/Graphite.mat");

            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "Lit Unity target";
            cube.transform.SetParent(stage, false);
            cube.transform.localRotation = Quaternion.Euler(23, 33, 19);
            cube.transform.localScale = Vector3.one * 1.55f;
            var renderer = cube.GetComponent<Renderer>();
            renderer.sharedMaterial = AssetDatabase.LoadAssetAtPath<Material>("Assets/Demo/Body.mat");

            var browser = new GameObject("Pointer Passthrough WebView").AddComponent<WebView>();
            browser.InitialUrl = "pointer-passthrough/index.html";
            browser.Options.Transparent = true;
            browser.Options.BackgroundColor = new Color32(0, 0, 0, 0);

            var controller = new SerializedObject(new GameObject("Pointer Passthrough Demo").AddComponent<PointerPassthroughDemo>());
            controller.FindProperty("browser").objectReferenceValue = browser;
            controller.FindProperty("sceneCamera").objectReferenceValue = camera;
            controller.FindProperty("stage").objectReferenceValue = stage;
            controller.FindProperty("target").objectReferenceValue = cube.GetComponent<Collider>();
            controller.FindProperty("targetRenderer").objectReferenceValue = renderer;
            controller.ApplyModifiedPropertiesWithoutUndo();

            if (!EditorSceneManager.SaveScene(scene, ScenePath))
                throw new System.InvalidOperationException($"Could not save {ScenePath}.");
            if (!EditorBuildSettings.scenes.Any(item => item.path == ScenePath))
                EditorBuildSettings.scenes = EditorBuildSettings.scenes.Append(new EditorBuildSettingsScene(ScenePath, true)).ToArray();
        }
    }
}
