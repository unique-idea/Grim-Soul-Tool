using Engine.Models;
using System;
using System.Threading.Tasks;

namespace Engine.Services.Interfaces
{
    public interface IEnemyScanner : IDisposable
    {
        /// <summary>
        /// Scans the Enemy Bar region for red line HP presence and the attached Energy region for OCR text.
        /// </summary>
        Task<EnemyEnergyInfo> ScanEnemyAndEnergyFromScreenAsync(
            int enemyX, int enemyY, int enemyW, int enemyH,
            int energyX, int energyY, int energyW, int energyH,
            int maxEnergy = 100);

        /// <summary>
        /// Fast screen check to see if an enemy red bar is currently present.
        /// </summary>
        bool CheckEnemyRedBarFromScreen(int enemyX, int enemyY, int enemyW, int enemyH);

        /// <summary>
        /// Measures the contiguous centered red HP bar width as a percentage (0..100%) of the Enemy Bar region width.
        /// Returns 0 if no valid centered horizontal red bar is found.
        /// </summary>
        double MeasureEnemyRedBarPercentageFromScreen(int enemyX, int enemyY, int enemyW, int enemyH);

        /// <summary>
        /// Captures the Energy region and reads the current energy value (0..maxEnergy) using HP-style multi-stage OCR.
        /// Returns (-1, rawText) if unreadable.
        /// </summary>
        Task<(int CurrentEnergy, string RawText)> ScanEnergyFromScreenAsync(
            int energyX, int energyY, int energyW, int energyH,
            int maxEnergy = 100);
    }
}
