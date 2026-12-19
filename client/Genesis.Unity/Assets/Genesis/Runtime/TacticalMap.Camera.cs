using UnityEngine;

namespace Genesis.Client
{
    internal sealed partial class TacticalMap
    {
        private const float OverviewYaw = 63f;
        private const float OverviewPitch = 29f;
        private const float FrameWidth = 0.93f;

        private static Quaternion OverviewRotation() => Quaternion.Euler(OverviewPitch, OverviewYaw, 0);

        private void PositionCamera(Rect rect)
        {
            var cameraTransform = camera.transform;
            float top = Mathf.Min(133f, rect.height * 0.18f);
            float bottom = Mathf.Min(127f, rect.height * 0.19f);
            float safeHeight = 1f - (top + bottom) / rect.height;

            if (map != null)
            {
                float aspect = rect.width / rect.height;
                float yaw = OverviewYaw * Mathf.Deg2Rad;
                float sin = Mathf.Sin(yaw);
                float cos = Mathf.Cos(yaw);
                float across = cos * Width + sin * Depth;
                float along = sin * Width + cos * Depth;
                const float sideClearance = 2.2f;
                const float heightClearance = 2.35f;
                float widthFit = (across + sideClearance) / (aspect * FrameWidth);

                // Flatten wider views instead of squeezing the board or cropping its corners.
                float pitchRatio = (widthFit * safeHeight - heightClearance) / along;
                float pitch = Mathf.Clamp(Mathf.Asin(Mathf.Clamp01(pitchRatio)) * Mathf.Rad2Deg, 16f, 35f);
                cameraTransform.rotation = Quaternion.Euler(pitch, OverviewYaw, 0);
                float heightFit = (along * Mathf.Sin(pitch * Mathf.Deg2Rad) + heightClearance) / safeHeight;
                camera.orthographicSize = Mathf.Max(4f, Mathf.Max(widthFit, heightFit) / (2f * zoom));
            }

            float rise = (bottom - top) / rect.height * camera.orthographicSize;
            cameraTransform.position = center - cameraTransform.forward * 74f - cameraTransform.up * rise;
        }
    }
}
