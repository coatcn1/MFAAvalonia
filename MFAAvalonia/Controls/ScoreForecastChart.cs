using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using MFAAvalonia.Helper;

namespace MFAAvalonia.Controls;

// 所有坐标都使用设备无关单位和真实 UTC 时间差；不补零、不按报点序号均分空档。
internal sealed class ScoreForecastPlot
{
    public Rect Area { get; }
    public long Start { get; }
    public long End { get; }
    public double Maximum { get; }
    public double Step { get; }
    public long[] TimeTicks { get; }

    internal ScoreForecastPlot(ScoreForecastRow row, long start, long end, double width, double height)
    {
        Area = new Rect(64, 12, Math.Max(1, width - 88), Math.Max(1, height - 68));
        Start = start;
        End = Math.Max(start + 1, end);
        var peak = Math.Max(1d, Math.Max(row.Predicted, row.History.Select(p => (double)p.Ep).DefaultIfEmpty().Max()));
        var rawStep = peak / 4;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(rawStep)));
        var fraction = rawStep / magnitude;
        Step = (fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10) * magnitude;
        Maximum = Math.Ceiling(peak / Step) * Step;
        var slots = Math.Max(1, (int)(Area.Width / 100));
        var desired = (End - Start) / (double)slots;
        long[] hours = [1, 3, 6, 12, 24, 48, 72, 168, 336, 720];
        var interval = hours.Select(h => h * 3600000).FirstOrDefault(ms => ms >= desired);
        if (interval == 0) interval = (long)Math.Ceiling(desired / 86400000) * 86400000;
        const long beijing = 8 * 3600000;
        var first = (long)Math.Ceiling((Start + beijing) / (double)interval) * interval - beijing;
        var ticks = new List<long>();
        for (var time = first; time <= End; time += interval) ticks.Add(time);
        TimeTicks = ticks.ToArray();
    }

    internal double X(long time) => Area.Left + (time - Start) / (double)(End - Start) * Area.Width;
    internal double TimeLabelX(long time, double width)
    {
        // 极窄布局可能容不下左右留白，先收缩标签边界，避免 Clamp 的下界超过上界。
        var right = Math.Max(0, width - 42);
        return Math.Clamp(X(time) - 18, Math.Min(Area.Left, right), right);
    }
    internal double Y(double ep) => Area.Bottom - ep / Maximum * Area.Height;
    internal Point Position(ScoreForecastPoint point) => new(X(point.Time), Y(point.Ep));
    internal static double Distance(Point a, Point b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
    internal static string TickText(long time) => DateTimeOffset.FromUnixTimeMilliseconds(time)
        .ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd\nHH:mm", CultureInfo.InvariantCulture);
    internal static string ScoreText(double ep) => ep >= 100000000 ? (ep / 100000000).ToString("0.##", CultureInfo.InvariantCulture) + "亿"
        : ep >= 10000 ? (ep / 10000).ToString("0.##", CultureInfo.InvariantCulture) + "万"
        : ep.ToString("0.##", CultureInfo.InvariantCulture);
}

public sealed class ScoreForecastChart : Control
{
    public static readonly StyledProperty<ScoreForecastRow?> RowProperty = AvaloniaProperty.Register<ScoreForecastChart, ScoreForecastRow?>(nameof(Row));
    public static readonly StyledProperty<long> StartAtProperty = AvaloniaProperty.Register<ScoreForecastChart, long>(nameof(StartAt));
    public static readonly StyledProperty<long> EndAtProperty = AvaloniaProperty.Register<ScoreForecastChart, long>(nameof(EndAt));
    public static readonly StyledProperty<IBrush> ForegroundProperty = AvaloniaProperty.Register<ScoreForecastChart, IBrush>(nameof(Foreground), Brushes.Gray);
    public static readonly StyledProperty<IBrush> HistoryBrushProperty = AvaloniaProperty.Register<ScoreForecastChart, IBrush>(nameof(HistoryBrush), Brushes.DodgerBlue);
    public ScoreForecastRow? Row { get => GetValue(RowProperty); set => SetValue(RowProperty, value); }
    public long StartAt { get => GetValue(StartAtProperty); set => SetValue(StartAtProperty, value); }
    public long EndAt { get => GetValue(EndAtProperty); set => SetValue(EndAtProperty, value); }
    public IBrush Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public IBrush HistoryBrush { get => GetValue(HistoryBrushProperty); set => SetValue(HistoryBrushProperty, value); }

    static ScoreForecastChart() => AffectsRender<ScoreForecastChart>(RowProperty, StartAtProperty, EndAtProperty, ForegroundProperty, HistoryBrushProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RowProperty || change.Property == StartAtProperty || change.Property == EndAtProperty)
            ToolTip.SetIsOpen(this, false);
    }

    private ScoreForecastPlot? Plot() => Row is { History.Length: > 0 } row && EndAt > StartAt && StartAt > 0
        ? new ScoreForecastPlot(row, StartAt, EndAt, Bounds.Width, Bounds.Height) : null;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        // 透明背景只建立命中区，不截获滚轮，继续由设置页处理纵向滚动。
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        if (Plot() is not { } plot || Row is not { } row) return;
        var axis = new Pen(Foreground, 1);
        for (double ep = 0; ep <= plot.Maximum; ep += plot.Step)
        {
            var y = plot.Y(ep);
            using (context.PushOpacity(0.16)) context.DrawLine(axis, new Point(plot.Area.Left, y), new Point(plot.Area.Right, y));
            Label(context, ScoreForecastPlot.ScoreText(ep), new Point(2, y - 7), 11);
        }
        foreach (var time in plot.TimeTicks)
        {
            var x = plot.X(time);
            using (context.PushOpacity(0.12)) context.DrawLine(axis, new Point(x, plot.Area.Top), new Point(x, plot.Area.Bottom));
            Label(context, ScoreForecastPlot.TickText(time), new Point(plot.TimeLabelX(time, Bounds.Width), plot.Area.Bottom + 8), 11);
        }
        var historyPen = new Pen(HistoryBrush, 2.5);
        // 路径保留全部实际点；报点撤回导致的分数下降同样忠实显示。
        var path = new StreamGeometry();
        using (var geometry = path.Open())
        {
            geometry.BeginFigure(plot.Position(row.History[0]), false);
            foreach (var point in row.History.Skip(1)) geometry.LineTo(plot.Position(point));
            geometry.EndFigure(false);
        }
        context.DrawGeometry(null, historyPen, path);
        var latest = plot.Position(row.History[^1]);
        var terminal = new Point(plot.X(EndAt), plot.Y(row.Predicted));
        context.DrawLine(new Pen(Foreground, 2, new DashStyle(new[] { 4d, 4d }, 0)), latest, terminal);
        context.DrawEllipse(HistoryBrush, null, latest, 4.5, 4.5);
        // 终点用空心方块，与实测末点的实心圆及虚线共同区分，避免仅依赖颜色。
        context.DrawRectangle(null, new Pen(Foreground, 2), new Rect(terminal.X - 4, terminal.Y - 4, 8, 8));
    }

    private void Label(DrawingContext context, string value, Point at, double size)
    {
        var text = new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default), size, Foreground);
        context.DrawText(text, at);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Plot() is not { } plot || Row is not { } row) return;
        var cursor = e.GetPosition(this);
        var nearest = row.History.Select(point => (Point: point, Distance: ScoreForecastPlot.Distance(plot.Position(point), cursor)))
            .MinBy(item => item.Distance);
        var terminal = new ScoreForecastPoint(EndAt, row.Predicted);
        var terminalDistance = ScoreForecastPlot.Distance(plot.Position(terminal), cursor);
        var isTerminal = terminalDistance < nearest.Distance;
        var selected = isTerminal ? terminal : nearest.Point;
        var distance = isTerminal ? terminalDistance : nearest.Distance;
        ToolTip.SetTip(this, $"{row.Rank} · {(isTerminal ? "预计终线" : "实测报点")}\n{selected.Ep.ToString("N0", CultureInfo.InvariantCulture)} EP\n{ScoreForecastResult.BeijingTime(selected.Time)}（北京时间）");
        ToolTip.SetIsOpen(this, distance <= 18);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        ToolTip.SetIsOpen(this, false);
    }
}
