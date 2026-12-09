// Made by eng/a64x/gen-programs.py from Programs.s: do not edit.

namespace Nunkernel.GuestCpu.Test;

/// <summary>The machine code of Programs.s, in runs by their offsets, and where each program starts.</summary>
internal static class Programs
{
    public const int Sum = 0x0;
    public const int Fib = 0x14;
    public const int Flags = 0x5c;
    public const int Exclusive = 0x84;
    public const int Atomics = 0x98;
    public const int Float = 0xc4;
    public const int FloatNaN = 0xe0;
    public const int Vectors = 0xec;
    public const int SelfModifying = 0x104;
    public const int Load = 0x144;
    public const int One = 0x158;
    public const int Two = 0x160;
    public const int Counting = 0x168;
    public const int Watch = 0x1bc;
    public const int GiveOne = 0x1d4;
    public const int Announce = 0x1dc;
    public const int Barriers = 0x1e8;
    public const int Across = 0x200;
    public const int Status = 0x220;
    public const int Convert = 0x24c;
    public const int InTurn = 0x270;
    public const int Sha512 = 0x2a0;
    public const int Poly = 0x2c4;
    public const int Floats = 0x2f4;
    public const int Kept = 0x324;
    public const int Deep = 0x344;
    public const int Others = 0x358;
    public const int CallFar = 0x384;
    public const int Far = 0x1100;

    public static readonly (int At, uint[] Words)[] Runs =
    [
        (0x0,
        [
            // Sum
            0xd2800000, //    0: mov x0, #0x0
            0x8b010000, //    4: add x0, x0, x1
            0xf1000421, //    8: subs x1, x1, #0x1
            0x54ffffc1, //    c: b.ne 4 <Sum+0x4>
            0x00000000, //   10: udf #0
            // Fib
            0x910003e9, //   14: mov x9, sp
            0x94000002, //   18: bl 20 <Fib+0xc>
            0x00000000, //   1c: udf #0
            0xf100081f, //   20: cmp x0, #0x2
            0x540001a3, //   24: b.cc 58 <Fib+0x44>
            0xa9be7bfd, //   28: stp x29, x30, [sp, #-32]!
            0xf9000bf3, //   2c: str x19, [sp, #16]
            0xaa0003f3, //   30: mov x19, x0
            0xd1000400, //   34: sub x0, x0, #0x1
            0x97fffffa, //   38: bl 20 <Fib+0xc>
            0xf9000fe0, //   3c: str x0, [sp, #24]
            0xd1000a60, //   40: sub x0, x19, #0x2
            0x97fffff7, //   44: bl 20 <Fib+0xc>
            0xf9400fe1, //   48: ldr x1, [sp, #24]
            0x8b010000, //   4c: add x0, x0, x1
            0xf9400bf3, //   50: ldr x19, [sp, #16]
            0xa8c27bfd, //   54: ldp x29, x30, [sp], #32
            0xd65f03c0, //   58: ret
            // Flags
            0xeb02003f, //   5c: cmp x1, x2
            0x14000001, //   60: b 64 <Flags+0x8>
            0x8b020025, //   64: add x5, x1, x2
            0x14000001, //   68: b 6c <Flags+0x10>
            0x9a9f37e3, //   6c: cset x3, cs
            0x5400006b, //   70: b.lt 7c <Flags+0x20>
            0xd2800040, //   74: mov x0, #0x2
            0x00000000, //   78: udf #0
            0xd2800020, //   7c: mov x0, #0x1
            0x00000000, //   80: udf #0
            // Exclusive
            0xc85f7c43, //   84: ldxr x3, [x2]
            0x91000463, //   88: add x3, x3, #0x1
            0xc8007c43, //   8c: stxr w0, x3, [x2]
            0xc8017c43, //   90: stxr w1, x3, [x2]
            0x00000000, //   94: udf #0
            // Atomics
            0xd2800143, //   98: mov x3, #0xa
            0xd2800284, //   9c: mov x4, #0x14
            0xc8a37c44, //   a0: cas x3, x4, [x2]
            0xd2800c65, //   a4: mov x5, #0x63
            0xd28000e6, //   a8: mov x6, #0x7
            0xc8a57c46, //   ac: cas x5, x6, [x2]
            0xd28003c7, //   b0: mov x7, #0x1e
            0xf8270048, //   b4: ldadd x7, x8, [x2]
            0xd2800c89, //   b8: mov x9, #0x64
            0xf829804a, //   bc: swp x9, x10, [x2]
            0x00000000, //   c0: udf #0
            // Float
            0x1e622820, //   c4: fadd d0, d1, d2
            0x1e630800, //   c8: fmul d0, d0, d3
            0x1e641800, //   cc: fdiv d0, d0, d4
            0x9e780000, //   d0: fcvtzs x0, d0
            0x1e622020, //   d4: fcmp d1, d2
            0x9a9f57e1, //   d8: cset x1, mi
            0x00000000, //   dc: udf #0
            // FloatNaN
            0xd28000e0, //   e0: mov x0, #0x7
            0x1e611820, //   e4: fdiv d0, d1, d1
            0x00000000, //   e8: udf #0
            // Vectors
            0x6e228c20, //   ec: cmeq v0.16b, v1.16b, v2.16b
            0x6f090404, //   f0: ushr v4.16b, v0.16b, #7
            0x4e31b885, //   f4: addv b5, v4.16b
            0x0e013ca0, //   f8: umov w0, v5.b[0]
            0x4ea28423, //   fc: add v3.4s, v1.4s, v2.4s
            0x00000000, //  100: udf #0
            // SelfModifying
            0xd2800000, //  104: mov x0, #0x0
            0xd2800063, //  108: mov x3, #0x3
            0x91000400, //  10c: add x0, x0, #0x1
            0xd1000463, //  110: sub x3, x3, #0x1
            0xf100047f, //  114: cmp x3, #0x1
            0x54ffffa8, //  118: b.hi 10c <SelfModifying+0x8>
            0xb4000106, //  11c: cbz x6, 13c <SelfModifying+0x38>
            0x18000104, //  120: ldr w4, 140 <SelfModifying+0x3c>
            0x10ffff45, //  124: adr x5, 10c <SelfModifying+0x8>
            0xb90000a4, //  128: str w4, [x5]
            0xd50b7525, //  12c: ic ivau, x5
            0xd2800006, //  130: mov x6, #0x0
            0xd2800043, //  134: mov x3, #0x2
            0x17fffff5, //  138: b 10c <SelfModifying+0x8>
            0x00000000, //  13c: udf #0
            0x91004000, //  140: add x0, x0, #0x10
            // Load
            0xd28000e0, //  144: mov x0, #0x7
            0xeb05009f, //  148: cmp x4, x5
            0xf9400022, //  14c: ldr x2, [x1]
            0x9a9fa7e3, //  150: cset x3, lt
            0x00000000, //  154: udf #0
            // One
            0xd2800020, //  158: mov x0, #0x1
            0x00000000, //  15c: udf #0
            // Two
            0xd2800040, //  160: mov x0, #0x2
            0x00000000, //  164: udf #0
            // Counting
            0xd2800023, //  168: mov x3, #0x1
            0xf8230044, //  16c: ldadd x3, x4, [x2]
            0x91002045, //  170: add x5, x2, #0x8
            0xc85f7ca6, //  174: ldxr x6, [x5]
            0x910004c6, //  178: add x6, x6, #0x1
            0xc8077ca6, //  17c: stxr w7, x6, [x5]
            0x35ffffa7, //  180: cbnz w7, 174 <Counting+0xc>
            0x91004045, //  184: add x5, x2, #0x10
            0xf94000a8, //  188: ldr x8, [x5]
            0xaa0803e9, //  18c: mov x9, x8
            0x9100050a, //  190: add x10, x8, #0x1
            0xc8a87caa, //  194: cas x8, x10, [x5]
            0xeb09011f, //  198: cmp x8, x9
            0x54ffff81, //  19c: b.ne 18c <Counting+0x24>
            0x91006045, //  1a0: add x5, x2, #0x18
            0xf82c30ab, //  1a4: ldset x12, x11, [x5]
            0xea0c017f, //  1a8: tst x11, x12
            0x9a8d15ad, //  1ac: cinc x13, x13, eq
            0xf1000400, //  1b0: subs x0, x0, #0x1
            0x54fffda1, //  1b4: b.ne 168 <Counting>
            0x00000000, //  1b8: udf #0
            // Watch
            0xd2800001, //  1bc: mov x1, #0x0
            0xd63f0140, //  1c0: blr x10
            0x91000421, //  1c4: add x1, x1, #0x1
            0xf100041f, //  1c8: cmp x0, #0x1
            0x54ffffa0, //  1cc: b.eq 1c0 <Watch+0x4>
            0x00000000, //  1d0: udf #0
            // GiveOne
            0xd2800020, //  1d4: mov x0, #0x1
            0xd65f03c0, //  1d8: ret
            // Announce
            0xb90000a4, //  1dc: str w4, [x5]
            0xd50b7525, //  1e0: ic ivau, x5
            0x00000000, //  1e4: udf #0
            // Barriers
            0xd5033bbf, //  1e8: dmb ish
            0xc89ffc41, //  1ec: stlr x1, [x2]
            0xd5033f9f, //  1f0: dsb sy
            0xd50339bf, //  1f4: dmb ishld
            0xc8dffc40, //  1f8: ldar x0, [x2]
            0x00000000, //  1fc: udf #0
            // Across
            0xf9000022, //  200: str x2, [x1]
            0xf9400023, //  204: ldr x3, [x1]
            0xa93f9c26, //  208: stp x6, x7, [x1, #-8]
            0xa97f9424, //  20c: ldp x4, x5, [x1, #-8]
            0xad3f8420, //  210: stp q0, q1, [x1, #-16]
            0x3cc00022, //  214: ldur q2, [x1]
            0xb8402028, //  218: ldur w8, [x1, #2]
            0x00000000, //  21c: udf #0
            // Status
            0xeb02003f, //  220: cmp x1, x2
            0xd53b4200, //  224: mrs x0, nzcv
            0xd51b4203, //  228: msr nzcv, x3
            0xd53b4204, //  22c: mrs x4, nzcv
            0x9a9f77e5, //  230: cset x5, vs
            0xd51b4426, //  234: msr fpsr, x6
            0x1e621820, //  238: fdiv d0, d1, d2
            0xd53b4427, //  23c: mrs x7, fpsr
            0xd51b4408, //  240: msr fpcr, x8
            0xd53b4409, //  244: mrs x9, fpcr
            0x00000000, //  248: udf #0
            // Convert
            0x1e780000, //  24c: fcvtzs w0, d0
            0x9e780001, //  250: fcvtzs x1, d0
            0x1e790022, //  254: fcvtzu w2, d1
            0x9e790023, //  258: fcvtzu x3, d1
            0x1e780044, //  25c: fcvtzs w4, d2
            0x9e600065, //  260: fcvtns x5, d3
            0x1e790086, //  264: fcvtzu w6, d4
            0xd53b4427, //  268: mrs x7, fpsr
            0x00000000, //  26c: udf #0
            // InTurn
            0x4c408000, //  270: ld2 {v0.16b-v1.16b}, [x0]
            0x4c9f8020, //  274: st2 {v0.16b-v1.16b}, [x1], #32
            0x4c404402, //  278: ld3 {v2.8h-v4.8h}, [x0]
            0x4c9f4422, //  27c: st3 {v2.8h-v4.8h}, [x1], #48
            0x4c400805, //  280: ld4 {v5.4s-v8.4s}, [x0]
            0x4c9f0825, //  284: st4 {v5.4s-v8.4s}, [x1], #64
            0x4cdf0009, //  288: ld4 {v9.16b-v12.16b}, [x0], #64
            0x0c9f0029, //  28c: st4 {v9.8b-v12.8b}, [x1], #32
            0x4cc28c0d, //  290: ld2 {v13.2d-v14.2d}, [x0], x2
            0x0c40400f, //  294: ld3 {v15.8b-v17.8b}, [x0]
            0x4c008c2d, //  298: st2 {v13.2d-v14.2d}, [x1]
            0x00000000, //  29c: udf #0
            // Sha512
            0xce628020, //  2a0: sha512h q0, q1, v2.2d
            0xce608423, //  2a4: sha512h2 q3, q1, v0.2d
            0xcec08024, //  2a8: sha512su0 v4.2d, v1.2d
            0xce638844, //  2ac: sha512su1 v4.2d, v2.2d, v3.2d
            0xce031005, //  2b0: eor3 v5.16b, v0.16b, v3.16b, v4.16b
            0xce648ca6, //  2b4: rax1 v6.2d, v5.2d, v4.2d
            0xce8534c7, //  2b8: xar v7.2d, v6.2d, v5.2d, #13
            0xce2614e8, //  2bc: bcax v8.16b, v7.16b, v6.16b, v5.16b
            0x00000000, //  2c0: udf #0
            // Poly
            0x2fa1a002, //  2c4: umull v2.2d, v0.2s, v1.s[1]
            0x6f812802, //  2c8: umlal2 v2.2d, v0.4s, v1.s[2]
            0x2ea18002, //  2cc: umlal v2.2d, v0.2s, v1.2s
            0x4fa18803, //  2d0: mul v3.4s, v0.4s, v1.s[3]
            0x4f2c5404, //  2d4: shl v4.4s, v0.4s, #12
            0x6f2c4404, //  2d8: sri v4.4s, v0.4s, #20
            0x6f270405, //  2dc: ushr v5.4s, v0.4s, #25
            0x6f275405, //  2e0: sli v5.4s, v0.4s, #7
            0x6f0d2406, //  2e4: urshr v6.16b, v0.16b, #3
            0x4f1e1426, //  2e8: ssra v6.8h, v1.8h, #2
            0x0f0c8c07, //  2ec: rshrn v7.8b, v0.8h, #4
            0x00000000, //  2f0: udf #0
            // Floats
            0x4e21d402, //  2f4: fadd v2.4s, v0.4s, v1.4s
            0x6e21dc03, //  2f8: fmul v3.4s, v0.4s, v1.4s
            0x4e21cc04, //  2fc: fmla v4.4s, v0.4s, v1.4s
            0x4ea1f405, //  300: fmin v5.4s, v0.4s, v1.4s
            0x6ea1e406, //  304: fcmgt v6.4s, v0.4s, v1.4s
            0x4ea1b807, //  308: fcvtzs v7.4s, v0.4s
            0x6e21d928, //  30c: ucvtf v8.4s, v9.4s
            0x6e21880a, //  310: frinta v10.4s, v0.4s
            0x4f81980d, //  314: fmul v13.4s, v0.4s, v1.s[2]
            0x9e640160, //  318: fcvtas x0, d11
            0x9e42c02c, //  31c: scvtf d12, x1, #16
            0x00000000, //  320: udf #0
            // Kept
            0x4e224420, //  324: sshl v0.16b, v1.16b, v2.16b
            0x6e224423, //  328: ushl v3.16b, v1.16b, v2.16b
            0xf94000a4, //  32c: ldr x4, [x5]
            0x94000002, //  330: bl 338 <Kept+0x14>
            0x00000000, //  334: udf #0
            0x8b020020, //  338: add x0, x1, x2
            0x8b040000, //  33c: add x0, x0, x4
            0xd65f03c0, //  340: ret
            // Deep
            0x91000421, //  344: add x1, x1, #0x1
            0xf1000400, //  348: subs x0, x0, #0x1
            0x54000040, //  34c: b.eq 354 <Deep+0x10>
            0x97fffffd, //  350: bl 344 <Deep>
            0x00000000, //  354: udf #0
            // Others
            0x910006b5, //  358: add x21, x21, #0x1
            0x8b1502d6, //  35c: add x22, x22, x21
            0x8b1602f7, //  360: add x23, x23, x22
            0x8b170318, //  364: add x24, x24, x23
            0x8b180339, //  368: add x25, x25, x24
            0x8b19035a, //  36c: add x26, x26, x25
            0x8b1a037b, //  370: add x27, x27, x26
            0xf1000400, //  374: subs x0, x0, #0x1
            0x54ffff01, //  378: b.ne 358 <Others>
            0x8b1a0361, //  37c: add x1, x27, x26
            0x00000000, //  380: udf #0
            // CallFar
            0x9400035f, //  384: bl 1100 <Far>
            0x910fa000, //  388: add x0, x0, #0x3e8
            0x00000000, //  38c: udf #0
        ]),
        (0x1100,
        [
            // Far
            0xd2800160, // 1100: mov x0, #0xb
            0xd65f03c0, // 1104: ret
        ]),
    ];
}
