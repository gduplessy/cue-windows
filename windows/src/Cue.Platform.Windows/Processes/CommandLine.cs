// Windows-only (ported from windows/spikes/CliSpike/ProcessHost.cs, plan 004).

using System.Text;

namespace Cue.Platform.Windows.Processes;

/// <summary>MSVCRT / <c>CommandLineToArgvW</c>-compatible quoting. An empty argument becomes <c>""</c>.</summary>
public static class CommandLine
{
    /// <summary><c>CreateProcessW</c> limit, including the terminating NUL.</summary>
    public const int MaxLength = 32_767;

    public static void Append(StringBuilder builder, string argument)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(argument);
        if (builder.Length != 0)
        {
            builder.Append(' ');
        }
        if (argument.Length != 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            builder.Append(argument);
            return;
        }

        builder.Append('"');
        var i = 0;
        while (i < argument.Length)
        {
            var c = argument[i++];
            if (c == '\\')
            {
                var backslashes = 1;
                while (i < argument.Length && argument[i] == '\\')
                {
                    i++;
                    backslashes++;
                }
                if (i == argument.Length)
                {
                    builder.Append('\\', backslashes * 2);
                }
                else if (argument[i] == '"')
                {
                    builder.Append('\\', (backslashes * 2) + 1).Append('"');
                    i++;
                }
                else
                {
                    builder.Append('\\', backslashes);
                }
                continue;
            }
            if (c == '"')
            {
                builder.Append("\\\"");
                continue;
            }
            builder.Append(c);
        }
        builder.Append('"');
    }
}
