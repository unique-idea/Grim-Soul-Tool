namespace Engine.Models
{
    /// <summary>
    /// Represents a detected location marker (e.g., 1-skull zone) on the Global Map inside Main Region (MR).
    /// </summary>
    public class DetectedMapLocation
    {
        /// <summary>Absolute physical screen X coordinate to click.</summary>
        public int ScreenX { get; set; }

        /// <summary>Absolute physical screen Y coordinate to click.</summary>
        public int ScreenY { get; set; }

        /// <summary>Relative X coordinate inside the scanned bitmap (MR).</summary>
        public int RelativeX { get; set; }

        /// <summary>Relative Y coordinate inside the scanned bitmap (MR).</summary>
        public int RelativeY { get; set; }

        /// <summary>Width of the detected skull cluster in pixels.</summary>
        public int Width { get; set; }

        /// <summary>Height of the detected skull cluster in pixels.</summary>
        public int Height { get; set; }

        /// <summary>Number of skulls represented by this marker (1 = Pine Grove / Pine Thicket / Ridge).</summary>
        public int SkullLevel { get; set; } = 1;

        /// <summary>Confidence score (0.0 - 1.0) based on hue, aspect ratio, and olive badge verification.</summary>
        public double Confidence { get; set; }
    }
}
