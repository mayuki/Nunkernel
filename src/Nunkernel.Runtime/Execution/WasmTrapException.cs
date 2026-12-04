namespace Nunkernel.Runtime.Execution;

/// <summary>Wasm のトラップ。</summary>
public sealed class WasmTrapException : Exception
{
    public WasmTrapException(string message) : base(message) { }
    public WasmTrapException(string message, Exception inner) : base(message, inner) { }

    /// <summary>
    /// 生成コード内で発生した CLR 例外をトラップとして扱うべきかを判定し、トラップに変換する。
    /// CIL の div は 0 除算・オーバーフローで例外を投げ、ldelem は範囲外で例外を投げる。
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
