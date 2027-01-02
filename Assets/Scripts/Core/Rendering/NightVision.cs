using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Sonoma.Core.Rendering
{
    // Night vision's settings, in a volume profile (NightVisionFeature draws it). Brightnesses are the HDR
    // picture's before tonemapping, where daylit ground is a few tenths.
    [Serializable, VolumeComponentMenu("Sonoma/Night Vision"), SupportedOnRenderPipeline(typeof(UniversalRenderPipelineAsset))]
    public sealed class NightVision : VolumeComponent, IPostProcessComponent
    {
        [Tooltip("How much colour the dark takes: 0 is off, 1 leaves none in the darkest parts.")]
        public ClampedFloatParameter Strength = new ClampedFloatParameter(0f, 0f, 1f);

        [Tooltip("Pixels this dark or darker are seen without colour.")]
        public MinFloatParameter Dark = new MinFloatParameter(0.015f, 1e-4f);

        [Tooltip("Pixels this bright or brighter keep their colour, even at night.")]
        public MinFloatParameter Bright = new MinFloatParameter(0.1f, 1e-4f);

        [Tooltip("The colour of what is seen without colour. Its brightness does not matter.")]
        public ColorParameter Tint = new ColorParameter(new Color(0.76f, 0.87f, 1f), hdr: false, showAlpha: false, showEyeDropper: true);

        [Tooltip("The light at the camera above which it is day and none of this happens, against about 1 at noon.")]
        public MinFloatParameter Daylight = new MinFloatParameter(0.15f, 1e-3f);

        [Tooltip("The least share of the effect above the air, where a planet's night side is in view in full sun.")]
        public ClampedFloatParameter Space = new ClampedFloatParameter(1f, 0f, 1f);

        public bool IsActive() => active && Strength.value > 0f;
    }
}
