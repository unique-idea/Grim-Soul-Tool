namespace Engine.Models
{
    /// <summary>
    /// Tracks visit counters across a full Global Map farming cycle:
    /// Home (Your Stronghold: 2) -> Skull-1 (Pine Thicket: 2) -> Skull-2 (Pine Grove: 1)
    /// -> Skull-1 (Pine Thicket: 2nd farm) -> Home (Your Stronghold) -> Enter Home -> Reset.
    /// </summary>
    public class FarmCycleState
    {
        public bool IsCycleActive { get; set; } = false;

        /// <summary>Remaining steps for Home (2 = start, 1 = departed, 0 = returned & entered).</summary>
        public int HomeCount { get; set; } = 2;

        /// <summary>Remaining farms for Skull-1 Pine Thicket (2 = 2 farms left, 1 = 1 farm left, 0 = done -> go home).</summary>
        public int Skull1Count { get; set; } = 2;

        /// <summary>Remaining farms for Skull-2 Pine Grove (1 = visit once, 0 = visited & entered).</summary>
        public int Skull2Count { get; set; } = 1;

        public void StartNewCycle()
        {
            IsCycleActive = true;
            HomeCount = 2;
            Skull1Count = 2;
            Skull2Count = 1;
        }

        public void Reset()
        {
            IsCycleActive = false;
            HomeCount = 2;
            Skull1Count = 2;
            Skull2Count = 1;
        }

        public bool IsCompleted => HomeCount <= 0 && Skull1Count <= 0 && Skull2Count <= 0;

        public string Summary => $"Active={IsCycleActive} | Home={HomeCount}, Skull1={Skull1Count}, Skull2={Skull2Count}";
    }
}
