using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;

namespace Weave;

internal static class NativePapCode
{
    internal static byte[] Build(nint callback)
    {
        var code = new Assembler(64);
        code.pushfq(); code.sub(rsp, 0xC8);
        code.mov(__qword_ptr[rsp + 0x20], rax); code.mov(__qword_ptr[rsp + 0x28], rcx); code.mov(__qword_ptr[rsp + 0x30], rdx);
        code.mov(__qword_ptr[rsp + 0x38], r9); code.mov(__qword_ptr[rsp + 0x40], r10); code.mov(__qword_ptr[rsp + 0x48], r11);
        code.movdqu(__xmmword_ptr[rsp + 0x60], xmm0); code.movdqu(__xmmword_ptr[rsp + 0x70], xmm1);
        code.movdqu(__xmmword_ptr[rsp + 0x80], xmm2); code.movdqu(__xmmword_ptr[rsp + 0x90], xmm3);
        code.movdqu(__xmmword_ptr[rsp + 0xA0], xmm4); code.movdqu(__xmmword_ptr[rsp + 0xB0], xmm5);
        code.mov(rcx, rdx); code.mov(edx, r8d); code.mov(rax, (ulong)callback); code.call(rax); code.mov(r8d, eax);
        code.movdqu(xmm0, __xmmword_ptr[rsp + 0x60]); code.movdqu(xmm1, __xmmword_ptr[rsp + 0x70]);
        code.movdqu(xmm2, __xmmword_ptr[rsp + 0x80]); code.movdqu(xmm3, __xmmword_ptr[rsp + 0x90]);
        code.movdqu(xmm4, __xmmword_ptr[rsp + 0xA0]); code.movdqu(xmm5, __xmmword_ptr[rsp + 0xB0]);
        code.mov(rax, __qword_ptr[rsp + 0x20]); code.mov(rcx, __qword_ptr[rsp + 0x28]); code.mov(rdx, __qword_ptr[rsp + 0x30]);
        code.mov(r9, __qword_ptr[rsp + 0x38]); code.mov(r10, __qword_ptr[rsp + 0x40]); code.mov(r11, __qword_ptr[rsp + 0x48]);
        code.add(rsp, 0xC8); code.popfq();
        using var stream = new MemoryStream(); code.Assemble(new StreamCodeWriter(stream), 0); return stream.ToArray();
    }
}
