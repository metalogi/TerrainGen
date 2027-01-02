using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.RenderGraphModule.Util;
using UnityEngine.Rendering.Universal;

namespace Sonoma.Core.Rendering
{
    // Draws the finished picture as an eye sees it in the dark (SonomaNightVision.shader): the darker a
    // pixel, the less colour, since only the rods still see. Before bloom and tonemapping.
    //
    // Once a picture, by the last camera of a stack, so that a ring's far side, which FarCameraStack draws
    // last, goes through it too: the far camera's renderer must have this feature as well. By day there is
    // no pass at all.
    public sealed class NightVisionFeature : ScriptableRendererFeature
    {
        // The light at the camera the terrain was last run from. TerrainRoot sets it every frame.
        public static EyeLight Eye = EyeLight.Day;

        // Serialized, so that a build has it.
        public Shader Shader;

        Material _material;
        Pass     _pass;

        static readonly int ParamsId = Shader.PropertyToID("_NightVision");
        static readonly int TintId   = Shader.PropertyToID("_NightVisionTint");

        // The Editor need not reload the domain on entering play, as with the world's origin.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetEye() => Eye = EyeLight.Day;

        public override void Create()
        {
            CoreUtils.Destroy(_material);
            _material = Shader != null ? CoreUtils.CreateEngineMaterial(Shader) : null;
            _pass     = new Pass { renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing, requiresIntermediateTexture = true };
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            ref CameraData camera = ref renderingData.cameraData;
            if (_material == null || camera.cameraType != CameraType.Game || !camera.postProcessEnabled || !camera.resolveFinalTarget) return;
            var settings = VolumeManager.instance.stack.GetComponent<NightVision>();
            if (settings == null || !settings.IsActive() || !Apply(_material, settings, Eye)) return;
            _pass.Material = _material;
            renderer.EnqueuePass(_pass);
        }

        // Sets the shader's numbers; false when there is nothing to draw. Public for a test.
        public static bool Apply(Material material, NightVision settings, in EyeLight eye)
        {
            float amount = settings.Strength.value * (float)eye.Night(settings.Daylight.value, settings.Space.value);
            if (amount < 1e-3f) return false;
            float dark = Mathf.Log(settings.Dark.value, 2f), bright = Mathf.Log(settings.Bright.value, 2f);
            material.SetVector(ParamsId, new Vector4(amount, dark, 1f / Mathf.Max(bright - dark, 0.01f), 0f));
            Color tint = settings.Tint.value.linear;
            float y = Mathf.Max(0.2126f * tint.r + 0.7152f * tint.g + 0.0722f * tint.b, 1e-4f);
            material.SetVector(TintId, new Vector4(tint.r / y, tint.g / y, tint.b / y, 0f));
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            CoreUtils.Destroy(_material);
            _material = null;
        }

        sealed class Pass : ScriptableRenderPass
        {
            public Material Material;

            public override void RecordRenderGraph(RenderGraph graph, ContextContainer frame)
            {
                var resources = frame.Get<UniversalResourceData>();
                if (resources.isActiveTargetBackBuffer) return;
                TextureHandle from = resources.activeColorTexture;
                TextureDesc desc = graph.GetTextureDesc(from);
                desc.name            = "_SonomaNightVision";
                desc.clearBuffer     = false;
                desc.msaaSamples     = MSAASamples.None;
                desc.bindTextureMS   = false;
                desc.depthBufferBits = DepthBits.None;
                // Not the picture's own 11, 11 and 10 bits, whose coarser blue turns a dark grey green.
                desc.format          = GraphicsFormat.R16G16B16A16_SFloat;
                TextureHandle to = graph.CreateTexture(desc);
                graph.AddBlitPass(new RenderGraphUtils.BlitMaterialParameters(from, to, Material, 0), passName: "Night Vision");
                resources.cameraColor = to;   // what bloom and tonemapping read, without a copy back
            }
        }
    }
}
