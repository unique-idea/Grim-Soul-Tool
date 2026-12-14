using Engine.Models;
using System.Collections.Generic;
using System.Drawing;

namespace Engine.Services.Interfaces
{
    /// <summary>
    /// Scans the Global Map inside Main Region (MR) to locate travel markers (Skull-1, Skull-2, Home/Stronghold)
    /// and the "Enter" button.
    /// </summary>
    public interface IGlobalMapScanner
    {
        /// <summary>
        /// Captures Main Region from screen and returns all detected 1-skull zone markers ordered by confidence descending.
        /// </summary>
        List<DetectedMapLocation> FindSkull1LocationsFromScreen(int mrX, int mrY, int mrW, int mrH);

        /// <summary>
        /// Analyzes a captured Global Map bitmap and returns all detected 1-skull zone markers ordered by confidence descending.
        /// </summary>
        List<DetectedMapLocation> FindSkull1LocationsFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0);

        /// <summary>
        /// Captures Main Region from screen and returns all detected 2-skull zone markers (Pine Grove) ordered by confidence descending.
        /// </summary>
        List<DetectedMapLocation> FindSkull2LocationsFromScreen(int mrX, int mrY, int mrW, int mrH);

        /// <summary>
        /// Analyzes a captured Global Map bitmap and returns all detected 2-skull zone markers ordered by confidence descending.
        /// </summary>
        List<DetectedMapLocation> FindSkull2LocationsFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0);

        /// <summary>
        /// Captures Main Region from screen and returns detected Stronghold / Home marker(s) ordered by confidence descending.
        /// </summary>
        List<DetectedMapLocation> FindHomeLocationsFromScreen(int mrX, int mrY, int mrW, int mrH);

        /// <summary>
        /// Analyzes a captured Global Map bitmap and returns detected Stronghold / Home marker(s) ordered by confidence descending.
        /// </summary>
        List<DetectedMapLocation> FindHomeLocationsFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0);

        /// <summary>
        /// Captures Main Region from screen and locates the "Enter" button verified by OCR. Returns null if not found.
        /// </summary>
        DetectedMapLocation? FindEnterButtonFromScreen(int mrX, int mrY, int mrW, int mrH);

        /// <summary>
        /// Locates the "Enter" button inside a captured Global Map bitmap (primarily via Player Knight Pin offset, with OCR fallback).
        /// </summary>
        DetectedMapLocation? FindEnterButtonFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0);

        /// <summary>
        /// Locates the green Player Knight Pin inside a captured Global Map bitmap.
        /// </summary>
        DetectedMapLocation? FindPlayerPinFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0);

        /// <summary>
        /// Captures Main Region and locates the "RUN" and "WALK" buttons on the travel popup form.
        /// Works regardless of whether the popup shows 3 buttons (Ride/Run/Walk) or 4 buttons (By Wagon/Ride/Run/Walk).
        /// </summary>
        (DetectedMapLocation? RunButton, DetectedMapLocation? WalkButton) FindTravelButtonsFromScreen(int mrX, int mrY, int mrW, int mrH);

        /// <summary>
        /// Locates the "RUN" and "WALK" buttons on a captured travel popup bitmap.
        /// </summary>
        (DetectedMapLocation? RunButton, DetectedMapLocation? WalkButton) FindTravelButtonsFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0);

        /// <summary>
        /// Reads the location title shown at the top-left of an open travel popup inside Main Region (e.g., "YOUR STRONGHOLD", "PINE THICKET", "PINE GROVE").
        /// </summary>
        string ReadTravelPopupTitleFromScreen(int mrX, int mrY, int mrW, int mrH);

        /// <summary>
        /// Reads the location title from a captured Main Region bitmap showing an open travel popup.
        /// </summary>
        string ReadTravelPopupTitleFromBitmap(Bitmap bitmap);

        /// <summary>
        /// Locates the top-right close (X) button of an open travel popup inside Main Region.
        /// </summary>
        DetectedMapLocation? FindPopupCloseButtonFromScreen(int mrX, int mrY, int mrW, int mrH);

        /// <summary>
        /// Locates the top-right close (X) button of an open travel popup from a bitmap.
        /// </summary>
        DetectedMapLocation? FindPopupCloseButtonFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0);

        /// <summary>
        /// Detects a Global Map Event Popup (narrower centered gold dialog with title on the top-right and [CLOSE]/[SHOW] buttons at bottom)
        /// and returns the screen coordinates of the bottom-left [CLOSE] button, or null if no event popup is open.
        /// </summary>
        DetectedMapLocation? FindEventPopupCloseButtonFromScreen(int mrX, int mrY, int mrW, int mrH);

        /// <summary>
        /// Detects a Global Map Event Popup from a captured bitmap and returns its bottom-left [CLOSE] button coordinates.
        /// </summary>
        DetectedMapLocation? FindEventPopupCloseButtonFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0);
    }
}
