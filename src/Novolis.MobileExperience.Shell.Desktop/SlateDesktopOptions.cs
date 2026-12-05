using Novolis.MobileExperience.Shell;

namespace Novolis.MobileExperience.Shell.Desktop;

/// <summary>Command-line presentation options for the Windows Slate prototype.</summary>
public sealed record SlateDesktopOptions(
    double Width,
    double Height,
    SlateNavigationEdge Navigation)
{
    /// <summary>Parses --width, --height, --size WIDTHxHEIGHT, and --edge.</summary>
    public static SlateDesktopOptions Parse(IReadOnlyList<string> args)
    {
        var width = 1920d;
        var height = 1200d;
        var navigation = SlateNavigationEdge.Automatic;

        for (var index = 0; index < args.Count; index++)
            index = ApplyDesktopArg(args, index, ref width, ref height, ref navigation);

        return new SlateDesktopOptions(Math.Max(320, width), Math.Max(480, height), navigation);
    }

    private static int ApplyDesktopArg(
        IReadOnlyList<string> args,
        int index,
        ref double width,
        ref double height,
        ref SlateNavigationEdge navigation)
    {
        switch (args[index].ToLowerInvariant())
        {
            case "--width" when TryReadDoubleArg(args, ref index, out var parsedWidth):
                width = parsedWidth;
                break;
            case "--height" when TryReadDoubleArg(args, ref index, out var parsedHeight):
                height = parsedHeight;
                break;
            case "--size" when TryReadStringArg(args, ref index, out var size):
                ParseSize(size, ref width, ref height);
                break;
            case "--edge" when TryReadStringArg(args, ref index, out var edge):
                navigation = ParseEdge(edge);
                break;
        }

        return index;
    }

    private static bool TryReadDoubleArg(IReadOnlyList<string> args, ref int index, out double value)
    {
        value = 0;
        if (index + 1 >= args.Count || !double.TryParse(args[index + 1], out value))
            return false;
        index++;
        return true;
    }

    private static bool TryReadStringArg(IReadOnlyList<string> args, ref int index, out string value)
    {
        value = string.Empty;
        if (index + 1 >= args.Count)
            return false;
        value = args[++index];
        return true;
    }

    private static void ParseSize(string value, ref double width, ref double height)
    {
        var parts = value.Split('x', 'X');
        if (parts.Length == 2
            && double.TryParse(parts[0], out var parsedWidth)
            && double.TryParse(parts[1], out var parsedHeight))
        {
            width = parsedWidth;
            height = parsedHeight;
        }
    }

    private static SlateNavigationEdge ParseEdge(string value) =>
        value.ToLowerInvariant() switch
        {
            "left" => SlateNavigationEdge.Left,
            "right" => SlateNavigationEdge.Right,
            "top" => SlateNavigationEdge.Top,
            "bottom" => SlateNavigationEdge.Bottom,
            _ => SlateNavigationEdge.Automatic,
        };
}