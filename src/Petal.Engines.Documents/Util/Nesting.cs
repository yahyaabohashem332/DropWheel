using System.Runtime.CompilerServices;

namespace Petal.Engines.Documents.Util;

/// <summary>
/// For methods that call themselves once for each level of a file's nesting. Running out of stack can't be caught and
/// closes the app with every job in it, so a file nested that deeply is refused while there is still room to say so.
/// </summary>
internal static class Nesting
{
    public static void Check()
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new InvalidDataException("This file is nested too deeply to be converted.");
    }
}
