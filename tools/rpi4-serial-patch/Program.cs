// Raspberry Pi 4 diagnostic build helper (HOST ONLY).
//
// Works on the COPY of Cosmos.Kernel.Core.dll in obj/.../cosmos/ref (the NuGet
// package is never touched) and redirects the kernel's early serial console:
//   Serial.ComInit()        -> ZonderqOS.Rpi4.Rpi4Uart.Init()
//   Serial.ComWrite(byte b) -> ZonderqOS.Rpi4.Rpi4Uart.Write(b)
// Rpi4Uart maps the Pi 4 PL011 (0xFE201000) as Device memory and writes it
// through the HHDM; see Rpi4Uart/Rpi4Uart.cs for why the stock path is silent
// on real hardware. The helper assembly is copied next to the patched core.
//
//   Rpi4SerialPatch <cosmos/ref/Cosmos.Kernel.Core.dll> <ZonderqOS.Rpi4Uart.dll>
using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class Program
{
    static int Main(string[] args)
    {
        if (args.Length != 2 || !File.Exists(args[0]) || !File.Exists(args[1]))
        {
            Console.Error.WriteLine("usage: Rpi4SerialPatch <cosmos/ref/Cosmos.Kernel.Core.dll> <ZonderqOS.Rpi4Uart.dll>");
            return 2;
        }
        string core = args[0];
        string refDir = Path.GetDirectoryName(Path.GetFullPath(core));
        string helperDst = Path.Combine(refDir, Path.GetFileName(args[1]));
        File.Copy(args[1], helperDst, true);

        string temp = core + ".rpi4.tmp";
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(refDir);
        using (var helper = AssemblyDefinition.ReadAssembly(helperDst))
        using (var asm = AssemblyDefinition.ReadAssembly(core, new ReaderParameters { AssemblyResolver = resolver }))
        {
            if (asm.MainModule.Types.Any(t => t.FullName == "ZonderqRpi4SerialPatched"))
            {
                Console.WriteLine("[RPI4-SERIAL] already patched: " + core);
                return 0;
            }
            var serial = asm.MainModule.GetType("Cosmos.Kernel.Core.IO.Serial");
            var uart = helper.MainModule.GetType("ZonderqOS.Rpi4.Rpi4Uart");
            if (serial == null || uart == null) { Console.Error.WriteLine("[RPI4-SERIAL] Serial or Rpi4Uart type not found"); return 1; }

            var comInit = serial.Methods.Single(m => m.Name == "ComInit" && m.Parameters.Count == 0);
            var comWrite = serial.Methods.Single(m => m.Name == "ComWrite" && m.Parameters.Count == 1);
            if (comWrite.Parameters[0].ParameterType.FullName != "System.Byte")
            { Console.Error.WriteLine("[RPI4-SERIAL] unexpected ComWrite signature"); return 1; }

            var init = asm.MainModule.ImportReference(uart.Methods.Single(m => m.Name == "Init"));
            var write = asm.MainModule.ImportReference(uart.Methods.Single(m => m.Name == "Write"));

            Replace(comInit, il => { il.Emit(OpCodes.Call, init); il.Emit(OpCodes.Ret); });
            Replace(comWrite, il => { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, write); il.Emit(OpCodes.Ret); });

            asm.MainModule.Types.Add(new TypeDefinition("", "ZonderqRpi4SerialPatched",
                TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed,
                asm.MainModule.TypeSystem.Object));
            asm.Write(temp);
        }
        File.Copy(temp, core, true);
        File.Delete(temp);

        int rc = PatchIrqTrace(Path.Combine(refDir, "Cosmos.Kernel.Core.ARM64.dll"), helperDst, refDir);
        if (rc != 0) return rc;
        Console.WriteLine("[RPI4-SERIAL] Serial.ComInit/ComWrite -> ZonderqOS.Rpi4.Rpi4Uart (Device-mapped PL011 at 0xFE201000): " + core);
        return 0;
    }

    // Diagnostic interrupt trace: ARM64InterruptController.Dispatch gets
    //   Rpi4Uart.TraceEntry(ctx.interrupt)            at entry
    //   Rpi4Uart.TraceIrq(<INTID>)                    right after GIC.AcknowledgeInterrupt()
    static int PatchIrqTrace(string path, string helperPath, string refDir)
    {
        string temp = path + ".rpi4.tmp";
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(refDir);
        using (var helper = AssemblyDefinition.ReadAssembly(helperPath))
        using (var asm = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = resolver }))
        {
            var ctl = asm.MainModule.GetType("Cosmos.Kernel.Core.ARM64.Cpu.ARM64InterruptController");
            var uart = helper.MainModule.GetType("ZonderqOS.Rpi4.Rpi4Uart");
            var dispatch = ctl?.Methods.SingleOrDefault(m => m.Name == "Dispatch" && m.Parameters.Count == 1);
            if (dispatch == null) { Console.Error.WriteLine("[RPI4-SERIAL] ARM64InterruptController.Dispatch not found"); return 1; }

            var traceEntry = asm.MainModule.ImportReference(uart.Methods.Single(m => m.Name == "TraceEntry"));
            var traceIrq = asm.MainModule.ImportReference(uart.Methods.Single(m => m.Name == "TraceIrq"));
            var il = dispatch.Body.GetILProcessor();
            var body = dispatch.Body.Instructions;

            var ack = body.FirstOrDefault(i => (i.OpCode == OpCodes.Call) && i.Operand is MethodReference mr && mr.Name == "AcknowledgeInterrupt");
            var fld = body.FirstOrDefault(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference fr && fr.Name == "interrupt");
            if (ack == null || fld == null) { Console.Error.WriteLine("[RPI4-SERIAL] Dispatch shape not recognised"); return 1; }
            if (((FieldReference)fld.Operand).FieldType.FullName != "System.UInt64")
            { Console.Error.WriteLine("[RPI4-SERIAL] IRQContext.interrupt is not ulong"); return 1; }

            il.InsertAfter(ack, il.Create(OpCodes.Call, traceIrq));
            var first = body[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, (FieldReference)fld.Operand));
            il.InsertBefore(first, il.Create(OpCodes.Call, traceEntry));
            asm.Write(temp);
        }
        File.Copy(temp, path, true);
        File.Delete(temp);
        Console.WriteLine("[RPI4-SERIAL] IRQ trace hooked into ARM64InterruptController.Dispatch: " + path);
        return 0;
    }

    static void Replace(MethodDefinition m, Action<ILProcessor> emit)
    {
        m.Body.Instructions.Clear();
        m.Body.ExceptionHandlers.Clear();
        m.Body.Variables.Clear();
        m.Body.InitLocals = false;
        emit(m.Body.GetILProcessor());
    }
}
