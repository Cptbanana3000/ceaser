namespace Caesar.App.Models;

/// <summary>
/// Normalized [0..1000] rectangle on the virtual desktop.
/// </summary>
public sealed record NormalizedRect(double Left, double Top, double Right, double Bottom)
{
    public double Width => Math.Max(0, Right - Left);
    public double Height => Math.Max(0, Bottom - Top);
    public bool IsValid => Width >= 15 && Height >= 15 && Left >= 0 && Top >= 0 && Right <= 1000 && Bottom <= 1000;

    public NormalizedRect Clamp()
    {
        double l = Math.Clamp(Left, 0, 995);
        double t = Math.Clamp(Top, 0, 995);
        double r = Math.Clamp(Right, l + 5, 1000);
        double b = Math.Clamp(Bottom, t + 5, 1000);
        return new NormalizedRect(Math.Round(l, 1), Math.Round(t, 1), Math.Round(r, 1), Math.Round(b, 1));
    }
}

/// <summary>
/// Calibrated rectangular grid on screen (e.g. 8x8 chess/checkers board, Minesweeper grid,
/// spreadsheet table, inventory grid) enabling exact sub-pixel cell center calculation.
/// </summary>
public sealed class LearnedGridCalibration
{
    public string Name { get; set; } = "grid";
    public int Cols { get; set; } = 8;
    public int Rows { get; set; } = 8;
    public double Left { get; set; }
    public double Top { get; set; }
    public double Right { get; set; }
    public double Bottom { get; set; }

    /// <summary>
    /// For chess-style algebraic grids (a1..h8):
    /// false = White at bottom (a1 bottom-left, h8 top-right);
    /// true = Black at bottom (h8 bottom-left, a1 top-right).
    /// </summary>
    public bool Flipped { get; set; }

    public DateTime LastVerifiedUtc { get; set; } = DateTime.UtcNow;

    public NormalizedRect Bounds => new NormalizedRect(Left, Top, Right, Bottom).Clamp();

    /// <summary>
    /// Computes exact normalized [0..1000] center coordinates for a grid cell.
    /// Supports chess algebraic notation ("e4", "a1".."h8" on 8x8) as well as universal
    /// 1-based "col,row" ("3,5") or "C3R5" coordinates for any grid size.
    /// </summary>
    public bool TryResolveCellCenter(string cellSpec, out double normX, out double normY)
    {
        normX = 0;
        normY = 0;
        if (string.IsNullOrWhiteSpace(cellSpec) || Cols < 1 || Rows < 1)
            return false;

        var bounds = Bounds;
        if (!bounds.IsValid)
            return false;

        var s = cellSpec.Trim().ToLowerInvariant();
        int colIndex = -1;
        int rowIndex = -1; // 0 = top row, Rows-1 = bottom row

        // 1) Algebraic chess-style notation (e.g. "e4", "a1", "h8") when Cols <= 26 and Rows <= 26
        if (s.Length is 2 or 3 && s[0] >= 'a' && s[0] < 'a' + Cols && int.TryParse(s[1..], out int rank) && rank >= 1 && rank <= Rows)
        {
            int file = s[0] - 'a'; // 0..Cols-1 (a..h)
            if (!Flipped)
            {
                colIndex = file;
                rowIndex = Rows - rank; // rank 1 at bottom, rank 8 at top
            }
            else
            {
                colIndex = (Cols - 1) - file; // h at left, a at right
                rowIndex = rank - 1;          // rank 1 at top, rank 8 at bottom
            }
        }
        // 2) Universal "C3R5" or "c3r5" (1-based column, 1-based top-down row)
        else if (s.StartsWith('c') && s.Contains('r'))
        {
            int rPos = s.IndexOf('r');
            if (int.TryParse(s[1..rPos], out int c1) && int.TryParse(s[(rPos + 1)..], out int r1)
                && c1 >= 1 && c1 <= Cols && r1 >= 1 && r1 <= Rows)
            {
                colIndex = c1 - 1;
                rowIndex = r1 - 1;
            }
        }
        // 3) Universal "col,row" (1-based column, 1-based top-down row)
        else if (s.Contains(','))
        {
            var parts = s.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 2
                && int.TryParse(parts[0], out int c1) && int.TryParse(parts[1], out int r1)
                && c1 >= 1 && c1 <= Cols && r1 >= 1 && r1 <= Rows)
            {
                colIndex = c1 - 1;
                rowIndex = r1 - 1;
            }
        }

        if (colIndex < 0 || rowIndex < 0 || colIndex >= Cols || rowIndex >= Rows)
            return false;

        double cellW = bounds.Width / Cols;
        double cellH = bounds.Height / Rows;
        normX = Math.Round(bounds.Left + (colIndex + 0.5) * cellW, 1);
        normY = Math.Round(bounds.Top + (rowIndex + 0.5) * cellH, 1);
        return true;
    }

    public string FormatCellLabel(int colIndex, int rowIndex)
    {
        if (Cols == 8 && Rows == 8)
        {
            char file = (char)('a' + (Flipped ? (7 - colIndex) : colIndex));
            int rank = Flipped ? (rowIndex + 1) : (8 - rowIndex);
            return $"{file}{rank}";
        }
        return $"{colIndex + 1},{rowIndex + 1}";
    }
}

public sealed class LearnedLesson
{
    public string Text { get; set; } = string.Empty;
    public string Category { get; set; } = "strategy"; // "strategy" | "correction" | "ui" | "user"
    public int ReinforcementCount { get; set; } = 1;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SavedReflexScript
{
    public string Name { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public double BestFps { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AppMemoryProfile
{
    public string AppKey { get; set; } = string.Empty;
    public int TotalAutonomousRuns { get; set; }
    public int VerifiedActions { get; set; }
    public int CorrectedFailures { get; set; }
    public List<LearnedLesson> Lessons { get; set; } = new();
    public Dictionary<string, LearnedGridCalibration> Grids { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, SavedReflexScript> ReflexScripts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AgentMemoryStore
{
    public int SchemaVersion { get; set; } = 1;
    public Dictionary<string, AppMemoryProfile> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
