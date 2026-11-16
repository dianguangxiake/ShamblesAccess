using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;

namespace ShamblesAccess.Module;

internal static class Il2CppNullableHelper
{
    public static bool TryGetInt(Il2CppSystem.Nullable<int>? nullable, out int value)
    {
        value = 0;
        if (nullable == null) return false;
        IntPtr ptr = nullable.Pointer;
        if (ptr == IntPtr.Zero) return false;

        try
        {
            IntPtr klass = IL2CPP.il2cpp_object_get_class(ptr);
            if (klass == Il2CppClassPointerStore<int>.NativeClassPtr)
            {
                value = Marshal.ReadInt32(IL2CPP.il2cpp_object_unbox(ptr));
                return true;
            }

            if (klass == Il2CppClassPointerStore<Il2CppSystem.Nullable<int>>.NativeClassPtr)
            {
                if (!nullable.HasValue) return false;
                value = nullable.Value;
                return true;
            }
        }
        catch { }

        return false;
    }

    public static bool TryGetEnum<TEnum>(Il2CppSystem.Nullable<TEnum>? nullable, out TEnum value)
        where TEnum : struct, Enum
    {
        value = default;
        if (nullable == null) return false;
        IntPtr ptr = nullable.Pointer;
        if (ptr == IntPtr.Zero) return false;

        try
        {
            IntPtr klass = IL2CPP.il2cpp_object_get_class(ptr);
            if (klass == Il2CppClassPointerStore<TEnum>.NativeClassPtr)
            {
                IntPtr unboxed = IL2CPP.il2cpp_object_unbox(ptr);
                Type underlying = Enum.GetUnderlyingType(typeof(TEnum));
                object raw = Marshal.SizeOf(underlying) switch
                {
                    1 => Marshal.ReadByte(unboxed),
                    2 => Marshal.ReadInt16(unboxed),
                    4 => Marshal.ReadInt32(unboxed),
                    8 => Marshal.ReadInt64(unboxed),
                    _ => Marshal.ReadInt32(unboxed)
                };
                value = (TEnum)Enum.ToObject(typeof(TEnum), raw);
                return true;
            }

            if (klass == Il2CppClassPointerStore<Il2CppSystem.Nullable<TEnum>>.NativeClassPtr)
            {
                if (!nullable.HasValue) return false;
                value = nullable.Value;
                return true;
            }
        }
        catch { }

        return false;
    }
}

