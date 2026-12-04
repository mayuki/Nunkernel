namespace Nunkernel.Runtime.Execution;

/// <summary>A Wasm trap.</summary>
public sealed class WasmTrapException : Exception
{
    public WasmTrapException(string message) : base(message) { }
    public WasmTrapException(string message, Exception inner) : base(message, inner) { }

    /// <summary>
    /// Decides whether a CLR exception raised in generated code is a trap, and converts it to one.
    /// CIL div throws on division by zero and overflow, and ldelem throws on an out-of-range index.
    /// </summary>
    public static bool TryTranslate(Exception ex, out WasmTrapException trap)
    {
        switch (ex)
        {
            case WasmTrapException t:
                trap = t;
                return true;
            case DivideByZeroException:
                trap = new WasmTrapException("integer divide by zero", ex);
                return true;
            case OverflowException:
                trap = new WasmTrapException("integer overflow", ex);
                return true;
            case IndexOutOfRangeException:
                trap = new WasmTrapException("undefined element (table index out of bounds)", ex);
                return true;
            case InsufficientExecutionStackException:
                trap = new WasmTrapException("call stack exhausted", ex);
                return true;
            default:
                trap = null!;
                return false;
        }
    }
}
