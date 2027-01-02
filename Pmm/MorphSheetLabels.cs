using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal sealed record MorphSheetTileInput(
    int TileIndex,
    int? PmxIndex,
    string LabelCode,
    string DisplayName,
    string[] RiskFlags,
    int Width,
    int Height,
    byte[] Rgba);

internal sealed record MorphSheetPageResult(
    int PageNumber,
    string FileName,
    int Width,
    int Height,
    int Cols,
    int Rows,
    int TileCount,
    object[] Tiles,
    byte[] Rgba);

internal static class MorphSheetLabels
{
    private const string FontFallbackStack = "Segoe UI, Yu Gothic UI, Microsoft YaHei UI, Meiryo, MS Gothic";
    private const string FlagPupilScaleRisk = "PUPIL_SCALE_RISK";
    private const string FlagEyeWidenRisk = "EYE_WIDEN_RISK";
    private const string FlagEyeOverlayOrSwap = "EYE_OVERLAY_OR_SWAP";
    private const string FlagSparseHeadOverlay = "SPARSE_HEAD_OVERLAY";

    private const byte BgR = 18;
    private const byte BgG = 20;
    private const byte BgB = 26;

    public static MorphSheetPageResult[] ComposePages(
        IReadOnlyList<MorphSheetTileInput> tiles,
        int tileSize,
        int maxCols,
        int maxTilesPerPage)
    {
        ValidateInputs(tiles, tileSize, maxCols, maxTilesPerPage);

        MorphSheetPageResult[]? results = null;
        ExceptionDispatchInfo? capturedError = null;

        // Program.cs uses top-level statements (MTA); run all WPF DirectWrite/RenderTargetBitmap
        // work inside a single dedicated short-lived STA thread and shut down its Dispatcher cleanly.
        var staThread = new Thread(() =>
        {
            try
            {
                results = ComposePagesOnSta(tiles, tileSize, maxCols, maxTilesPerPage);
            }
            catch (Exception ex)
            {
                capturedError = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        })
        {
            Name = "MorphSheetLabels-STA",
            IsBackground = true
        };

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        capturedError?.Throw();
        return results ?? throw new InvalidOperationException("morph sheet composition produced no pages");
    }

    private static void ValidateInputs(
        IReadOnlyList<MorphSheetTileInput> tiles,
        int tileSize,
        int maxCols,
        int maxTilesPerPage)
    {
        Template.Require(tiles != null && tiles.Count > 0, "morph sheet requires at least one tile");
        Template.Require(tileSize is >= 64 and <= 512, "morph sheet tileSize must be in 64..512");
        Template.Require(maxCols is >= 1 and <= 16, "morph sheet maxCols must be in 1..16");
        Template.Require(maxTilesPerPage is >= 1 and <= 128, "morph sheet maxTilesPerPage must be in 1..128");

        for (int i = 0; i < tiles!.Count; i++)
        {
            var tile = tiles[i];
            Template.Require(tile != null, $"morph sheet tile {i} is null");
            Template.Require(tile!.Width > 0 && tile.Height > 0, $"morph sheet tile {i} dimensions must be positive");
            long expectedLong = (long)tile.Width * tile.Height * 4L;
            Template.Require(expectedLong <= int.MaxValue, $"morph sheet tile {i} dimensions overflow RGBA buffer size");
            int expectedBytes = checked(tile.Width * tile.Height * 4);
            Template.Require(
                tile.Rgba != null && tile.Rgba.Length == expectedBytes,
                $"morph sheet tile {i} RGBA length must equal Width * Height * 4");
        }
    }

    private static MorphSheetPageResult[] ComposePagesOnSta(
        IReadOnlyList<MorphSheetTileInput> tiles,
        int tileSize,
        int maxCols,
        int maxTilesPerPage)
    {
        var fontFamily = new FontFamily(FontFallbackStack);
        var codeTypeface = new Typeface(fontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        var nameTypeface = new Typeface(fontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var badgeTypeface = new Typeface(fontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        var numberSubstitution = new NumberSubstitution();

        var barBackdropBrush = CreateFrozenBrush(Color.FromArgb(215, 12, 14, 20));
        var codeAmberBrush = CreateFrozenBrush(Color.FromRgb(0xFF, 0xD1, 0x66));
        var codeNeutralBrush = CreateFrozenBrush(Color.FromRgb(0x7C, 0xE8, 0xA0));
        var nameWhiteBrush = CreateFrozenBrush(Color.FromRgb(0xF4, 0xF6, 0xFA));
        var badgeTextBrush = CreateFrozenBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
        var pupilBadgeBrush = CreateFrozenBrush(Color.FromRgb(0xC6, 0x28, 0x28));
        var widenBadgeBrush = CreateFrozenBrush(Color.FromRgb(0xE6, 0x51, 0x00));
        var eyeBadgeBrush = CreateFrozenBrush(Color.FromRgb(0x00, 0x83, 0x8F));
        var decalBadgeBrush = CreateFrozenBrush(Color.FromRgb(0x6D, 0x4C, 0x41));

        var barDividerPen = CreateFrozenPen(Color.FromArgb(90, 140, 152, 176), 1.0);
        var badgeOutlinePen = CreateFrozenPen(Color.FromArgb(96, 255, 255, 255), 0.75);

        int barHeight = Math.Clamp(tileSize / 6, 22, 42);
        double barTop = tileSize - barHeight;

        var barClip = new RectangleGeometry(new Rect(1, barTop, tileSize - 2, barHeight - 1));
        barClip.Freeze();
        var badgeClip = new RectangleGeometry(new Rect(1, 1, tileSize - 2, barTop - 1));
        badgeClip.Freeze();

        var rtb = new RenderTargetBitmap(tileSize, tileSize, 96, 96, PixelFormats.Pbgra32);
        int tileStride = checked(tileSize * 4);
        var overlayPbgra = new byte[checked(tileSize * tileStride)];

        var visual = new DrawingVisual();
        TextOptions.SetTextFormattingMode(visual, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(visual, TextRenderingMode.Grayscale);
        TextOptions.SetTextHintingMode(visual, TextHintingMode.Fixed);

        maxTilesPerPage = Math.Min(maxTilesPerPage, maxCols * (Raster.MaxPngDimension / tileSize));
        int pageCount = (tiles.Count + maxTilesPerPage - 1) / maxTilesPerPage;
        var pages = new MorphSheetPageResult[pageCount];

        for (int pageIndex = 0; pageIndex < pageCount; pageIndex++)
        {
            int pageNumber = pageIndex + 1;
            int pageStart = pageIndex * maxTilesPerPage;
            int tileCount = Math.Min(maxTilesPerPage, tiles.Count - pageStart);
            int cols = Math.Min(tileCount, maxCols);
            int rows = (tileCount + cols - 1) / cols;
            int pageW = checked(cols * tileSize);
            int pageH = checked(rows * tileSize);

            var pageRgba = new byte[checked(pageW * pageH * 4)];
            FillBackground(pageRgba);

            var tileMetadata = new object[tileCount];

            for (int localIndex = 0; localIndex < tileCount; localIndex++)
            {
                var tile = tiles[pageStart + localIndex];
                int col = localIndex % cols;
                int row = localIndex / cols;
                int dstX0 = col * tileSize;
                int dstY0 = row * tileSize;

                string[] riskFlags = tile.RiskFlags ?? [];
                bool hasPupilRisk = HasRiskFlag(riskFlags, FlagPupilScaleRisk);
                bool hasEyeWidenRisk = HasRiskFlag(riskFlags, FlagEyeWidenRisk);
                bool hasEyeOverlay = HasRiskFlag(riskFlags, FlagEyeOverlayOrSwap);
                bool hasSparseDecal = HasRiskFlag(riskFlags, FlagSparseHeadOverlay);

                BlitOrResampleTile(tile.Rgba, tile.Width, tile.Height, pageRgba, pageW, dstX0, dstY0, tileSize);

                RenderTileOverlay(
                    visual,
                    rtb,
                    overlayPbgra,
                    tileStride,
                    tileSize,
                    barHeight,
                    barTop,
                    tile.LabelCode,
                    tile.DisplayName,
                    hasPupilRisk,
                    hasEyeWidenRisk,
                    hasEyeOverlay,
                    hasSparseDecal,
                    codeTypeface,
                    nameTypeface,
                    badgeTypeface,
                    numberSubstitution,
                    barBackdropBrush,
                    codeAmberBrush,
                    codeNeutralBrush,
                    nameWhiteBrush,
                    badgeTextBrush,
                    pupilBadgeBrush,
                    widenBadgeBrush,
                    eyeBadgeBrush,
                    decalBadgeBrush,
                    barDividerPen,
                    badgeOutlinePen,
                    barClip,
                    badgeClip);

                CompositePremultipliedBgraOverRgba(overlayPbgra, tileSize, pageRgba, pageW, dstX0, dstY0);

                (byte borderR, byte borderG, byte borderB) = hasPupilRisk
                    ? ((byte)0xC6, (byte)0x28, (byte)0x28)
                    : hasEyeWidenRisk
                        ? ((byte)0xE6, (byte)0x51, (byte)0x00)
                        : hasEyeOverlay
                            ? ((byte)0x00, (byte)0x83, (byte)0x8F)
                            : hasSparseDecal
                                ? ((byte)0x6D, (byte)0x4C, (byte)0x41)
                                : ((byte)50, (byte)56, (byte)68);
                DrawTileBorder(pageRgba, pageW, dstX0, dstY0, tileSize, borderR, borderG, borderB);

                tileMetadata[localIndex] = new
                {
                    tileIndex = tile.TileIndex,
                    pmxIndex = tile.PmxIndex,
                    labelCode = tile.LabelCode ?? string.Empty,
                    name = tile.DisplayName ?? string.Empty,
                    riskFlags,
                    page = pageNumber,
                    col,
                    row,
                    x = dstX0,
                    y = dstY0,
                    width = tileSize,
                    height = tileSize
                };
            }

            pages[pageIndex] = new MorphSheetPageResult(
                PageNumber: pageNumber,
                FileName: $"sheet-{pageNumber:D2}.png",
                Width: pageW,
                Height: pageH,
                Cols: cols,
                Rows: rows,
                TileCount: tileCount,
                Tiles: tileMetadata,
                Rgba: pageRgba);
        }

        return pages;
    }

    private static void RenderTileOverlay(
        DrawingVisual visual,
        RenderTargetBitmap rtb,
        byte[] overlayPbgra,
        int tileStride,
        int tileSize,
        int barHeight,
        double barTop,
        string? rawLabelCode,
        string? rawDisplayName,
        bool hasPupilRisk,
        bool hasEyeWidenRisk,
        bool hasEyeOverlay,
        bool hasSparseDecal,
        Typeface codeTypeface,
        Typeface nameTypeface,
        Typeface badgeTypeface,
        NumberSubstitution numberSubstitution,
        Brush barBackdropBrush,
        Brush codeAmberBrush,
        Brush codeNeutralBrush,
        Brush nameWhiteBrush,
        Brush badgeTextBrush,
        Brush pupilBadgeBrush,
        Brush widenBadgeBrush,
        Brush eyeBadgeBrush,
        Brush decalBadgeBrush,
        Pen barDividerPen,
        Pen badgeOutlinePen,
        RectangleGeometry barClip,
        RectangleGeometry badgeClip)
    {
        using (DrawingContext dc = visual.RenderOpen())
        {
            // Bottom label bar backdrop + subtle top separator hairline.
            dc.DrawRectangle(barBackdropBrush, null, new Rect(0, barTop, tileSize, barHeight));
            dc.DrawLine(barDividerPen, new Point(1, barTop + 0.5), new Point(tileSize - 1, barTop + 0.5));

            string codeText = SanitizeSingleLine(rawLabelCode);
            string nameText = SanitizeSingleLine(rawDisplayName);

            double padX = Math.Clamp(tileSize * 0.03, 4.0, 10.0);
            double fontSize = Math.Clamp(barHeight * 0.46, 10.0, 17.0);
            double usableWidth = Math.Max(8.0, tileSize - 2.0 * padX);
            double interiorTop = barTop + 1.0;
            double interiorHeight = Math.Max(1.0, barHeight - 2.0);
            double cursorX = padX;
            double? codeBaselineY = null;

            dc.PushClip(barClip);

            if (codeText.Length > 0)
            {
                bool isNeutral = string.Equals(codeText, "NEUTRAL", StringComparison.OrdinalIgnoreCase);
                Brush codeBrush = isNeutral ? codeNeutralBrush : codeAmberBrush;

                var codeFt = new FormattedText(
                    codeText,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    codeTypeface,
                    fontSize,
                    codeBrush,
                    numberSubstitution,
                    TextFormattingMode.Display,
                    pixelsPerDip: 1.0)
                {
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis,
                    MaxTextWidth = usableWidth
                };

                double codeY = interiorTop + (interiorHeight - codeFt.Height) * 0.5;
                dc.DrawText(codeFt, new Point(cursorX, codeY));
                codeBaselineY = codeY + codeFt.Baseline;

                double codeAdvance = Math.Ceiling(Math.Max(codeFt.Width, codeFt.WidthIncludingTrailingWhitespace));
                double gap = Math.Clamp(fontSize * 0.45, 4.0, 8.0);
                cursorX += codeAdvance + gap;
            }

            double remainingWidth = (tileSize - padX) - cursorX;
            if (nameText.Length > 0 && remainingWidth >= 8.0)
            {
                var nameFt = new FormattedText(
                    nameText,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    nameTypeface,
                    fontSize,
                    nameWhiteBrush,
                    numberSubstitution,
                    TextFormattingMode.Display,
                    pixelsPerDip: 1.0)
                {
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis,
                    MaxTextWidth = remainingWidth
                };

                double nameY = codeBaselineY.HasValue
                    ? codeBaselineY.Value - nameFt.Baseline
                    : interiorTop + (interiorHeight - nameFt.Height) * 0.5;
                double maxNameY = Math.Max(interiorTop, interiorTop + interiorHeight - nameFt.Height);
                nameY = Math.Clamp(nameY, interiorTop, maxNameY);
                dc.DrawText(nameFt, new Point(cursorX, nameY));
            }

            dc.Pop();

            // Top-right risk pill badges (stacked neatly from top-right without colliding with bottom bar).
            int activeBadgeCount =
                (hasPupilRisk ? 1 : 0)
                + (hasEyeWidenRisk ? 1 : 0)
                + (hasEyeOverlay ? 1 : 0)
                + (hasSparseDecal ? 1 : 0);
            if (activeBadgeCount > 0)
            {
                double badgeFontSize = Math.Clamp(tileSize * 0.055, 8.5, 13.0);
                double badgeMarginX = Math.Clamp(tileSize * 0.025, 3.0, 8.0);
                double badgeMarginY = Math.Clamp(tileSize * 0.025, 3.0, 8.0);
                double badgePadX = Math.Clamp(badgeFontSize * 0.40, 3.0, 6.0);
                double badgePadY = Math.Clamp(badgeFontSize * 0.16, 1.5, 3.0);
                double badgeGapY = Math.Clamp(tileSize * 0.015, 2.0, 4.0);

                if (activeBadgeCount > 1)
                {
                    double estimatedPillH = Math.Ceiling(badgeFontSize * 1.35) + 2.0 * badgePadY;
                    double estimatedStackH = activeBadgeCount * estimatedPillH + (activeBadgeCount - 1) * badgeGapY;
                    double availableH = (barTop - 2.0) - badgeMarginY;
                    if (estimatedStackH > availableH)
                    {
                        badgeMarginY = Math.Min(badgeMarginY, 2.0);
                        badgeGapY = Math.Min(badgeGapY, 1.0);
                        badgePadY = Math.Min(badgePadY, 1.0);
                        double compactAvailableH = Math.Max(1.0, (barTop - 2.0) - badgeMarginY);
                        double perBadgeH = (compactAvailableH - (activeBadgeCount - 1) * badgeGapY) / activeBadgeCount;
                        badgeFontSize = Math.Clamp((perBadgeH - 2.0 * badgePadY - 1.0) / 1.35, 6.5, badgeFontSize);
                        badgePadX = Math.Clamp(badgeFontSize * 0.40, 2.5, 6.0);
                    }
                }

                double maxBadgeTextWidth = Math.Max(8.0, tileSize - 2.0 * badgeMarginX - 2.0 * badgePadX);
                double badgeY = badgeMarginY;

                dc.PushClip(badgeClip);

                if (hasPupilRisk)
                {
                    DrawRiskBadge(
                        dc,
                        "[!PUPIL]",
                        pupilBadgeBrush,
                        badgeTextBrush,
                        badgeOutlinePen,
                        badgeTypeface,
                        badgeFontSize,
                        numberSubstitution,
                        tileSize,
                        barTop,
                        badgeMarginX,
                        badgePadX,
                        badgePadY,
                        badgeGapY,
                        maxBadgeTextWidth,
                        ref badgeY);
                }

                if (hasEyeWidenRisk)
                {
                    DrawRiskBadge(
                        dc,
                        "[WIDEN]",
                        widenBadgeBrush,
                        badgeTextBrush,
                        badgeOutlinePen,
                        badgeTypeface,
                        badgeFontSize,
                        numberSubstitution,
                        tileSize,
                        barTop,
                        badgeMarginX,
                        badgePadX,
                        badgePadY,
                        badgeGapY,
                        maxBadgeTextWidth,
                        ref badgeY);
                }

                if (hasEyeOverlay)
                {
                    DrawRiskBadge(
                        dc,
                        "[EYE]",
                        eyeBadgeBrush,
                        badgeTextBrush,
                        badgeOutlinePen,
                        badgeTypeface,
                        badgeFontSize,
                        numberSubstitution,
                        tileSize,
                        barTop,
                        badgeMarginX,
                        badgePadX,
                        badgePadY,
                        badgeGapY,
                        maxBadgeTextWidth,
                        ref badgeY);
                }

                if (hasSparseDecal)
                {
                    DrawRiskBadge(
                        dc,
                        "[DECAL]",
                        decalBadgeBrush,
                        badgeTextBrush,
                        badgeOutlinePen,
                        badgeTypeface,
                        badgeFontSize,
                        numberSubstitution,
                        tileSize,
                        barTop,
                        badgeMarginX,
                        badgePadX,
                        badgePadY,
                        badgeGapY,
                        maxBadgeTextWidth,
                        ref badgeY);
                }

                dc.Pop();
            }
        }

        rtb.Clear();
        rtb.Render(visual);
        rtb.CopyPixels(overlayPbgra, tileStride, 0);
    }

    private static void DrawRiskBadge(
        DrawingContext dc,
        string badgeLabel,
        Brush backgroundBrush,
        Brush textBrush,
        Pen outlinePen,
        Typeface badgeTypeface,
        double badgeFontSize,
        NumberSubstitution numberSubstitution,
        int tileSize,
        double barTop,
        double badgeMarginX,
        double badgePadX,
        double badgePadY,
        double badgeGapY,
        double maxBadgeTextWidth,
        ref double badgeY)
    {
        var badgeFt = new FormattedText(
            badgeLabel,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            badgeTypeface,
            badgeFontSize,
            textBrush,
            numberSubstitution,
            TextFormattingMode.Display,
            pixelsPerDip: 1.0)
        {
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
            MaxTextWidth = maxBadgeTextWidth
        };

        double textW = Math.Ceiling(badgeFt.Width);
        double textH = Math.Ceiling(badgeFt.Height);
        double pillW = Math.Min(tileSize - 2.0 * badgeMarginX, textW + 2.0 * badgePadX);
        double pillH = textH + 2.0 * badgePadY;

        if (badgeY + pillH > barTop - 2.0)
            return;

        double pillX = Math.Max(2.0, tileSize - badgeMarginX - pillW);
        double radius = Math.Clamp(pillH * 0.22, 2.5, 4.0);

        dc.DrawRoundedRectangle(backgroundBrush, outlinePen, new Rect(pillX, badgeY, pillW, pillH), radius, radius);

        double textX = pillX + (pillW - badgeFt.Width) * 0.5;
        double textY = badgeY + (pillH - badgeFt.Height) * 0.5;
        dc.DrawText(badgeFt, new Point(textX, textY));

        badgeY += pillH + badgeGapY;
    }

    private static void FillBackground(byte[] pageRgba)
    {
        for (int i = 0; i < pageRgba.Length; i += 4)
        {
            pageRgba[i] = BgR;
            pageRgba[i + 1] = BgG;
            pageRgba[i + 2] = BgB;
            pageRgba[i + 3] = 255;
        }
    }

    private static void BlitOrResampleTile(
        byte[] src,
        int srcW,
        int srcH,
        byte[] dst,
        int dstStridePixels,
        int dstX0,
        int dstY0,
        int tileSize)
    {
        if (srcW == tileSize && srcH == tileSize)
        {
            for (int y = 0; y < tileSize; y++)
            {
                int srcRow = y * srcW * 4;
                int dstRow = ((dstY0 + y) * dstStridePixels + dstX0) * 4;
                for (int x = 0; x < tileSize; x++)
                {
                    int sp = srcRow + x * 4;
                    int dp = dstRow + x * 4;
                    dst[dp] = src[sp];
                    dst[dp + 1] = src[sp + 1];
                    dst[dp + 2] = src[sp + 2];
                    dst[dp + 3] = 255;
                }
            }
            return;
        }

        Span<int> x0Map = stackalloc int[tileSize];
        Span<int> x1Map = stackalloc int[tileSize];
        Span<double> fxMap = stackalloc double[tileSize];

        for (int dx = 0; dx < tileSize; dx++)
        {
            double sx = ((dx + 0.5) * srcW / tileSize) - 0.5;
            int ix0 = (int)Math.Floor(sx);
            x0Map[dx] = Math.Clamp(ix0, 0, srcW - 1);
            x1Map[dx] = Math.Clamp(ix0 + 1, 0, srcW - 1);
            fxMap[dx] = sx - ix0;
        }

        for (int dy = 0; dy < tileSize; dy++)
        {
            double sy = ((dy + 0.5) * srcH / tileSize) - 0.5;
            int iy0 = (int)Math.Floor(sy);
            double fy = sy - iy0;
            int y0 = Math.Clamp(iy0, 0, srcH - 1);
            int y1 = Math.Clamp(iy0 + 1, 0, srcH - 1);
            double oneMinusFy = 1.0 - fy;

            int srcRow0 = y0 * srcW;
            int srcRow1 = y1 * srcW;
            int dstRow = (dstY0 + dy) * dstStridePixels + dstX0;

            for (int dx = 0; dx < tileSize; dx++)
            {
                double fx = fxMap[dx];
                double oneMinusFx = 1.0 - fx;
                double w00 = oneMinusFx * oneMinusFy;
                double w10 = fx * oneMinusFy;
                double w01 = oneMinusFx * fy;
                double w11 = fx * fy;

                int x0 = x0Map[dx];
                int x1 = x1Map[dx];
                int p00 = (srcRow0 + x0) * 4;
                int p10 = (srcRow0 + x1) * 4;
                int p01 = (srcRow1 + x0) * 4;
                int p11 = (srcRow1 + x1) * 4;
                int dp = (dstRow + dx) * 4;

                dst[dp] = (byte)Math.Clamp((int)Math.Round(
                    src[p00] * w00 + src[p10] * w10 + src[p01] * w01 + src[p11] * w11), 0, 255);
                dst[dp + 1] = (byte)Math.Clamp((int)Math.Round(
                    src[p00 + 1] * w00 + src[p10 + 1] * w10 + src[p01 + 1] * w01 + src[p11 + 1] * w11), 0, 255);
                dst[dp + 2] = (byte)Math.Clamp((int)Math.Round(
                    src[p00 + 2] * w00 + src[p10 + 2] * w10 + src[p01 + 2] * w01 + src[p11 + 2] * w11), 0, 255);
                dst[dp + 3] = 255;
            }
        }
    }

    private static void CompositePremultipliedBgraOverRgba(
        byte[] overlayPbgra,
        int tileSize,
        byte[] pageRgba,
        int pageStridePixels,
        int dstX0,
        int dstY0)
    {
        for (int y = 0; y < tileSize; y++)
        {
            int srcRow = y * tileSize * 4;
            int dstRow = ((dstY0 + y) * pageStridePixels + dstX0) * 4;

            for (int x = 0; x < tileSize; x++)
            {
                int sp = srcRow + x * 4;
                byte sa = overlayPbgra[sp + 3];
                if (sa == 0)
                    continue;

                int dp = dstRow + x * 4;
                byte sb = overlayPbgra[sp];
                byte sg = overlayPbgra[sp + 1];
                byte sr = overlayPbgra[sp + 2];

                if (sa == 255)
                {
                    pageRgba[dp] = sr;
                    pageRgba[dp + 1] = sg;
                    pageRgba[dp + 2] = sb;
                    pageRgba[dp + 3] = 255;
                }
                else
                {
                    int invA = 255 - sa;
                    int outR = sr + ((pageRgba[dp] * invA + 127) / 255);
                    int outG = sg + ((pageRgba[dp + 1] * invA + 127) / 255);
                    int outB = sb + ((pageRgba[dp + 2] * invA + 127) / 255);
                    pageRgba[dp] = (byte)Math.Min(255, outR);
                    pageRgba[dp + 1] = (byte)Math.Min(255, outG);
                    pageRgba[dp + 2] = (byte)Math.Min(255, outB);
                    pageRgba[dp + 3] = 255;
                }
            }
        }
    }

    private static void DrawTileBorder(
        byte[] pageRgba,
        int pageStridePixels,
        int dstX0,
        int dstY0,
        int tileSize,
        byte r,
        byte g,
        byte b)
    {
        int topRow = dstY0 * pageStridePixels + dstX0;
        int bottomRow = (dstY0 + tileSize - 1) * pageStridePixels + dstX0;

        for (int x = 0; x < tileSize; x++)
        {
            int pt = (topRow + x) * 4;
            pageRgba[pt] = r;
            pageRgba[pt + 1] = g;
            pageRgba[pt + 2] = b;
            pageRgba[pt + 3] = 255;

            int pb = (bottomRow + x) * 4;
            pageRgba[pb] = r;
            pageRgba[pb + 1] = g;
            pageRgba[pb + 2] = b;
            pageRgba[pb + 3] = 255;
        }

        int rightX = dstX0 + tileSize - 1;
        for (int y = 1; y < tileSize - 1; y++)
        {
            int rowBase = (dstY0 + y) * pageStridePixels;

            int pl = (rowBase + dstX0) * 4;
            pageRgba[pl] = r;
            pageRgba[pl + 1] = g;
            pageRgba[pl + 2] = b;
            pageRgba[pl + 3] = 255;

            int pr = (rowBase + rightX) * 4;
            pageRgba[pr] = r;
            pageRgba[pr + 1] = g;
            pageRgba[pr + 2] = b;
            pageRgba[pr + 3] = 255;
        }
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenPen(Color color, double thickness)
    {
        var pen = new Pen(CreateFrozenBrush(color), thickness);
        pen.Freeze();
        return pen;
    }

    private static bool HasRiskFlag(string[]? riskFlags, string flag)
    {
        if (riskFlags == null || riskFlags.Length == 0)
            return false;
        for (int i = 0; i < riskFlags.Length; i++)
        {
            if (string.Equals(riskFlags[i], flag, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string SanitizeSingleLine(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        Span<char> buffer = value.Length <= 256 ? stackalloc char[value.Length] : new char[value.Length];
        int len = 0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\0')
                continue;
            buffer[len++] = (c == '\r' || c == '\n' || c == '\t') ? ' ' : c;
        }
        return new string(buffer[..len]).Trim();
    }
}
