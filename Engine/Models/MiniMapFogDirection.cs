namespace Engine.Models
{
    /// <summary>
    /// Direction from the player (Mini Map center) toward the nearest continuous light gray-brown fog
    /// ("màn sương" / zone exit border) detected on the Mini Map.
    /// </summary>
    public class MiniMapFogDirection
    {
        public bool HasFog { get; set; }
        public int FogPixelCount { get; set; }
        public double DirX { get; set; }
        public double DirY { get; set; }
        public double NearestDistance { get; set; }
        public string Keys { get; set; } = string.Empty;
    }
}
