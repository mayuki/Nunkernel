namespace Nunkernel.Host;

/// <summary>カーネルの終了の種類。</summary>
public enum ExitKind
{
    /// <summary>電源オフ (0)、停止 (1)、再起動 (2)。</summary>
    Halt,
    /// <summary>カーネルパニック (253)。</summary>
    Panic,
    /// <summary>Wasm のトラップまたはカーネル内の例外 (254)。</summary>
    Trap,
    /// <summary>ホストの不変条件の違反 (255)。</summary>
    Fatal,
    /// <summary>ホストからの停止要求。</summary>
    Stopped,
}

/// <summary>カーネルの実行結果。終了コードは上流 unkernel の CLI と同じ。</summary>
public sealed record ExitResult(int Code, string Reason, ExitKind Kind, Exception? Error = null)
{
    public const int CodePowerOff = 0;
    public const int CodeHalt = 1;
    public const int CodeRestart = 2;
    public const int CodePanic = 253;
    public const int CodeTrap = 254;
    public const int CodeFatal = 255;
}

/// <summary>
/// 中断中のカーネルタスクのスタックを巻き戻すための例外 (上流の STACK_DROPPED に相当)。
/// 生成コードには try/finally が無いので、カーネルのコードを実行せずに CLR スタックだけが巻き戻る。
/// </summary>
public sealed class StackDroppedException : Exception
{
    public StackDroppedException() : base("kernel task stack dropped") { }
}
