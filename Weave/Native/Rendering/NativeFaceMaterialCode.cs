using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;

namespace Weave;

internal static class NativeFaceMaterialCode
{
    internal static byte[] Build(int resourceOffset, int shaderOffset)
    {
        var code = new Assembler(64); var missing = code.CreateLabel(); var done = code.CreateLabel();
        code.test(rcx, rcx); code.jz(missing);
        code.mov(rax, __qword_ptr[rcx + resourceOffset]); code.cmp(__qword_ptr[rax + shaderOffset], r9); code.jmp(done);
        code.Label(ref missing); code.test(rsp, rsp);
        code.Label(ref done); code.nop();
        using var stream = new MemoryStream(); code.Assemble(new StreamCodeWriter(stream), 0); return stream.ToArray();
    }
}
