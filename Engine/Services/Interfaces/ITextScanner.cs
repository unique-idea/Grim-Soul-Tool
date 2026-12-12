using System.Drawing;
using System.Threading.Tasks;

namespace Engine.Services.Interfaces
{
    /// <summary>
    /// Scans a screen region and extracts visible text using OCR.
    /// </summary>
    public interface ITextScanner
    {
        /// <summary>
        /// Captures the specified screen rectangle and returns recognized text.
        /// </summary>
        Task<string> ScanTextFromScreenAsync(int x, int y, int width, int height);

        /// <summary>
        /// Runs OCR preprocessing and recognition on an already-captured bitmap.
        /// </summary>
        string ScanTextFromBitmap(Bitmap bitmap);

        /// <summary>
        /// Computes fuzzy similarity (0.0 - 1.0) between scanned OCR text and expected text.
        /// </summary>
        double GetTextSimilarity(string? scannedText, string? expectedText);

        /// <summary>
        /// Returns true if scanned OCR text closely matches expected text (default 70% similarity).
        /// </summary>
        bool IsTextSimilar(string? scannedText, string? expectedText, double minSimilarity = 0.70);
    }
}
