// The programs of EngineTests. Each ends at an undefined word (udf #0), where the engine has nothing to run.
// Programs.cs is made from this file: see eng/a64x/gen-programs.py.
        .text
        .arch armv8.2-a+lse+sha3

Sum:    // x0 = 1 + 2 + ... + x1
        mov     x0, #0
1:      add     x0, x0, x1
        subs    x1, x1, #1
        b.ne    1b
        udf     #0

Fib:    // x0 = fib(x0), by calls and returns; x9 = the stack pointer it started with
        mov     x9, sp
        bl      2f
        udf     #0
2:      cmp     x0, #2
        b.lo    3f
        stp     x29, x30, [sp, #-32]!
        str     x19, [sp, #16]
        mov     x19, x0
        sub     x0, x0, #1
        bl      2b
        str     x0, [sp, #24]
        sub     x0, x19, #2
        bl      2b
        ldr     x1, [sp, #24]
        add     x0, x0, x1
        ldr     x19, [sp, #16]
        ldp     x29, x30, [sp], #32
3:      ret

Flags:  // NZCV set in one block and read two blocks on: x0 = 1 if x1 < x2 (signed), else 2; x3 = the carry of x1 - x2
        cmp     x1, x2
        b       4f
4:      add     x5, x1, x2
        b       5f
5:      cset    x3, cs
        b.lt    6f
        mov     x0, #2
        udf     #0
6:      mov     x0, #1
        udf     #0

Exclusive: // x0 = the status of a store-exclusive after its load, x1 = of a second one; [x2] is one more
        ldxr    x3, [x2]
        add     x3, x3, #1
        stxr    w0, x3, [x2]
        stxr    w1, x3, [x2]
        udf     #0

Atomics: // on [x2], which holds 10: a CAS that passes, one that fails, LDADD, SWP
        mov     x3, #10
        mov     x4, #20
        cas     x3, x4, [x2]
        mov     x5, #99
        mov     x6, #7
        cas     x5, x6, [x2]
        mov     x7, #30
        ldadd   x7, x8, [x2]
        mov     x9, #100
        swp     x9, x10, [x2]
        udf     #0

Float:  // d0 = (d1 + d2) * d3 / d4, x0 = d0 as an integer, x1 = 1 if d1 < d2
        fadd    d0, d1, d2
        fmul    d0, d0, d3
        fdiv    d0, d0, d4
        fcvtzs  x0, d0
        fcmp    d1, d2
        cset    x1, mi
        udf     #0

FloatNaN: // x0 = 7, then d1 / d1
        mov     x0, #7
        fdiv    d0, d1, d1
        udf     #0

Vectors: // v0 = where the bytes of v1 and v2 are equal, x0 = how many are; v3 = v1 + v2 in 32-bit lanes
        cmeq    v0.16b, v1.16b, v2.16b
        ushr    v4.16b, v0.16b, #7
        addv    b5, v4.16b
        umov    w0, v5.b[0]
        add     v3.4s, v1.4s, v2.4s
        udf     #0

SelfModifying: // the loop at 7 runs twice adding 1, has its add replaced by one adding 16, and runs once more
        mov     x0, #0
        mov     x3, #3
7:      add     x0, x0, #1
        sub     x3, x3, #1
        cmp     x3, #1
        b.hi    7b
        cbz     x6, 8f
        ldr     w4, 9f
        adr     x5, 7b
        str     w4, [x5]
        ic      ivau, x5
        mov     x6, #0
        mov     x3, #2
        b       7b
8:      udf     #0
9:      add     x0, x0, #16

Load:   // x0 = 7, then a load from x1; x3 = 1 if x4 < x5 (set before the load, read after it)
        mov     x0, #7
        cmp     x4, x5
        ldr     x2, [x1]
        cset    x3, lt
        udf     #0

One:    // x0 = 1
        mov     x0, #1
        udf     #0

Two:    // x0 = 2
        mov     x0, #2
        udf     #0

Counting: // x0 times: one more in [x2] (LDADD), in [x2, #8] (a load- and store-exclusive loop) and in [x2, #16] (CAS); bit x12 set in [x2, #24] (LDSET), which x13 counts when it was not set
10:     mov     x3, #1
        ldadd   x3, x4, [x2]
        add     x5, x2, #8
11:     ldxr    x6, [x5]
        add     x6, x6, #1
        stxr    w7, x6, [x5]
        cbnz    w7, 11b
        add     x5, x2, #16
        ldr     x8, [x5]
12:     mov     x9, x8
        add     x10, x8, #1
        cas     x8, x10, [x5]
        cmp     x8, x9
        b.ne    12b
        add     x5, x2, #24
        ldset   x12, x11, [x5]
        tst     x11, x12
        cinc    x13, x13, eq
        subs    x0, x0, #1
        b.ne    10b
        udf     #0

Watch:  // calls the function at x10 until it gives something other than 1, which is x0; x1 = the calls
        mov     x1, #0
13:     blr     x10
        add     x1, x1, #1
        cmp     x0, #1
        b.eq    13b
        udf     #0

GiveOne: // a function: x0 = 1
        mov     x0, #1
        ret

Announce: // stores w4 at x5 and announces it as code
        str     w4, [x5]
        ic      ivau, x5
        udf     #0

Barriers: // x0 = [x2] after a store-release, between full barriers
        dmb     ish
        stlr    x1, [x2]
        dsb     sy
        dmb     ishld
        ldar    x0, [x2]
        udf     #0

Across: // loads and stores at x1, which is four bytes before a page's end
        str     x2, [x1]
        ldr     x3, [x1]
        stp     x6, x7, [x1, #-8]
        ldp     x4, x5, [x1, #-8]
        stp     q0, q1, [x1, #-16]
        ldur    q2, [x1]
        ldur    w8, [x1, #2]
        udf     #0

Sizes:  // stores of eight, four and two bytes of x2 at x1, x1 + 8 and x1 + 12, and what loads of those sizes find there: x3, w4,
        // w5, and x6 = the four bytes at x1 + 12 with their sign. Each at a register and x11, which is 0: none is of a group.
        mov     x11, #0
        str     x2, [x1, x11]
        add     x9, x1, #8
        str     w2, [x9, x11]
        add     x10, x1, #12
        strh    w2, [x10, x11]
        ldr     x3, [x1, x11]
        ldr     w4, [x9, x11]
        ldrh    w5, [x10, x11]
        ldrsw   x6, [x10, x11]
        udf     #0

Between: // the accesses of one group, through x1, with other instructions between them: x2, x24, x5, x6 = the words at x1, and
        // x25 = x24 + x13 is stored behind them and read again as x7; x4 = the word at x10 + x11, x9 one more
        ldr     x2, [x1]
        add     x9, x9, #1
        ldr     x24, [x1, #8]
        add     x25, x24, x13
        ldr     x5, [x1, #16]
        ldr     x4, [x10, x11]
        ldr     x6, [x1, #24]
        cbz     x14, 20f
        str     x25, [x1, #32]
        ldr     x7, [x1, #32]
20:     udf     #0

Status: // NZCV and the FP status as registers: x0 = NZCV after a compare of x1 and x2, set again from x3 and read as x4 and by a branch (x5);
        // FPSR set from x6 and read as x7 after a division of d1 by d2; FPCR set from x8 and read as x9
        cmp     x1, x2
        mrs     x0, nzcv
        msr     nzcv, x3
        mrs     x4, nzcv
        cset    x5, vs
        msr     fpsr, x6
        fdiv    d0, d1, d2
        mrs     x7, fpsr
        msr     fpcr, x8
        mrs     x9, fpcr
        udf     #0

Convert: // FP values converted that the integer cannot hold: w0 and x1 = d0 toward zero, w2 and x3 = d1 without a sign, w4 = d2,
        // x5 = d3 to the nearest, w6 = d4 without a sign; x7 = FPSR
        fcvtzs  w0, d0
        fcvtzs  x1, d0
        fcvtzu  w2, d1
        fcvtzu  x3, d1
        fcvtzs  w4, d2
        fcvtns  x5, d3
        fcvtzu  w6, d4
        mrs     x7, fpsr
        udf     #0

InTurn: // the bytes at x0 into registers, element by element in turn, and back to memory at x1: by two, three and four, of
        // several sizes, whole registers and halves; x0 and x1 move as the instructions say (x2 for the last)
        ld2     {v0.16b, v1.16b}, [x0]
        st2     {v0.16b, v1.16b}, [x1], #32
        ld3     {v2.8h, v3.8h, v4.8h}, [x0]
        st3     {v2.8h, v3.8h, v4.8h}, [x1], #48
        ld4     {v5.4s, v6.4s, v7.4s, v8.4s}, [x0]
        st4     {v5.4s, v6.4s, v7.4s, v8.4s}, [x1], #64
        ld4     {v9.16b, v10.16b, v11.16b, v12.16b}, [x0], #64
        st4     {v9.8b, v10.8b, v11.8b, v12.8b}, [x1], #32
        ld2     {v13.2d, v14.2d}, [x0], x2
        ld3     {v15.8b, v16.8b, v17.8b}, [x0]
        st2     {v13.2d, v14.2d}, [x1]
        udf     #0

Sha512: // SHA-512's two halves of a round and its schedule's two steps on v0.. v4, then SHA-3's four operations on the results
        sha512h   q0, q1, v2.2d
        sha512h2  q3, q1, v0.2d
        sha512su0 v4.2d, v1.2d
        sha512su1 v4.2d, v2.2d, v3.2d
        eor3      v5.16b, v0.16b, v3.16b, v4.16b
        rax1      v6.2d, v5.2d, v4.2d
        xar       v7.2d, v6.2d, v5.2d, #13
        bcax      v8.16b, v7.16b, v6.16b, v5.16b
        udf     #0

Poly:   // multiplications by an element, with sums, as a MAC's inner loop has them; bits shifted into a register, as a cipher's rotation
        umull   v2.2d, v0.2s, v1.s[1]
        umlal2  v2.2d, v0.4s, v1.s[2]
        umlal   v2.2d, v0.2s, v1.2s
        mul     v3.4s, v0.4s, v1.s[3]
        shl     v4.4s, v0.4s, #12
        sri     v4.4s, v0.4s, #20
        ushr    v5.4s, v0.4s, #25
        sli     v5.4s, v0.4s, #7
        urshr   v6.16b, v0.16b, #3
        ssra    v6.8h, v1.8h, #2
        rshrn   v7.8b, v0.8h, #4
        udf     #0

Floats: // vectors of four singles: v2 = v0 + v1, v3 = v0 * v1, v4 += v0 * v1 (fused), v5 = the smaller, v6 = where v0 is above v1,
        // v7 = v0 as integers toward zero, v8 = v9's unsigned integers as singles, v10 = v0 rounded with halves away from zero,
        // v13 = v0 by v1's third; x0 = d11 rounded so, d12 = x1 counting 65536ths
        fadd    v2.4s, v0.4s, v1.4s
        fmul    v3.4s, v0.4s, v1.4s
        fmla    v4.4s, v0.4s, v1.4s
        fmin    v5.4s, v0.4s, v1.4s
        fcmgt   v6.4s, v0.4s, v1.4s
        fcvtzs  v7.4s, v0.4s
        ucvtf   v8.4s, v9.4s
        frinta  v10.4s, v0.4s
        fmul    v13.4s, v0.4s, v1.s[2]
        fcvtas  x0, d11
        scvtf   d12, x1, #16
        udf     #0

Kept:   // what generated code uses of the host's and a caller on Windows expects back as it was: v0 and v3 = v1's bytes
        // shifted by v2's signed counts (the host's XMM4 to XMM7), x0 = x1 + x2 + what is at x5, by a call
        sshl    v0.16b, v1.16b, v2.16b
        ushl    v3.16b, v1.16b, v2.16b
        ldr     x4, [x5]
        bl      14f
        udf     #0
14:     add     x0, x1, x2
        add     x0, x0, x4
        ret

Deep:   // x0 calls, each made inside the one before and none returned from; x1 counts them
15:     add     x1, x1, #1
        subs    x0, x0, #1
        b.eq    16f
        bl      15b
16:     udf     #0

Others: // x0 times: registers that a C compiler's code keeps values in, each added to the next; x1 = the last two's sum
18:     add     x21, x21, #1
        add     x22, x22, x21
        add     x23, x23, x22
        add     x24, x24, x23
        add     x25, x25, x24
        add     x26, x26, x25
        add     x27, x27, x26
        subs    x0, x0, #1
        b.ne    18b
        add     x1, x27, x26
        udf     #0

CallFar: // x0 = what the function at x10's page start + 0x100 leaves there, called by a branch across pages
        bl      Far
        add     x0, x0, #1000
        udf     #0

Pad:    .balign 4096
        .skip   0x100
Far:    mov     x0, #11
        ret
