using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;

namespace Weave;

internal static class NativeAnimationLodCode
{
    internal const int Mask = 4095;
    internal const int Watch = 0, Request = 1, Skipped = 2, Forced = 3, Sampled = 4, NativeSkip = 5;
    
    internal static byte[] Build(nint table, nint skipTarget = 0)
    {
        var code = new Assembler(64);
        var original = code.CreateLabel();
        code.push(rax);
        code.push(rdx);
        code.mov(rax, rbx);
        code.shr(rax, 8);
        code.and(eax, Mask);
        code.shl(rax, 5);
        code.mov(rdx, (ulong)table);
        code.add(rax, rdx);
        code.cmp(__qword_ptr[rax], rbx);
        code.jne(original);
        code.mov(rdx, __qword_ptr[rbx + 0xB8]);
        code.cmp(__qword_ptr[rax + 8], rdx);
        code.jne(original);
        code.mov(rdx, __qword_ptr[rbx + 0x68]);
        code.cmp(__qword_ptr[rax + 16], rdx);
        code.jne(original);
        var state = __dword_ptr[rax + 24];
        if (skipTarget == 0)
        {
            var allowed = code.CreateLabel();
            var requested = code.CreateLabel();
            var evaluate = code.CreateLabel();
            code.test(bpl, bpl);
            code.jnz(evaluate);
            code.mov(state, NativeSkip);
            code.jmp(original);
            code.Label(ref evaluate);
            code.cmp(__byte_ptr[rbx + 0xFC], 0);
            code.je(allowed);
            code.mov(state, Forced);
            code.jmp(original);
            code.Label(ref allowed);
            code.cmp(state, Request);
            code.je(requested);
            code.mov(state, Sampled);
            code.jmp(original);
            code.Label(ref requested);
            code.mov(state, Skipped);
            code.mov(bpl, 0);
        }
        else
        {
            code.cmp(state, Skipped);
            code.jne(original);
            code.cmp(__byte_ptr[rbx + 0xFC], 0);
            code.jne(original);
            code.pop(rdx);
            code.pop(rax);
            code.mov(rax, (ulong)skipTarget);
            code.jmp(rax);
        }
        code.Label(ref original);
        code.pop(rdx);
        code.pop(rax);
        using var stream = new MemoryStream();
        code.Assemble(new StreamCodeWriter(stream), 0);
        return stream.ToArray();
    }
}
