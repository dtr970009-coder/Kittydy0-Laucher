using System.Runtime.InteropServices;

namespace KittyDy0Launcher;

/// <summary>
/// Kiểm tra Vulkan runtime một cách an toàn. Probe chỉ tạo Vulkan instance và liệt kê GPU,
/// không tạo device, không yêu cầu extension và không thay đổi cấu hình renderer của Horizon.
/// </summary>
public static class VulkanProbe
{
    private const int VkSuccess = 0;
    private const uint VkStructureTypeInstanceCreateInfo = 1;

    // VkInstanceCreateInfo có kích thước 64 byte trên ABI Windows x64.
    // Các khoảng đệm căn chỉnh con trỏ được CLR áp dụng với Sequential layout mặc định.
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct VkInstanceCreateInfo
    {
        public uint sType;
        public IntPtr pNext;
        public uint flags;
        public IntPtr pApplicationInfo;
        public uint enabledLayerCount;
        public IntPtr ppEnabledLayerNames;
        public uint enabledExtensionCount;
        public IntPtr ppEnabledExtensionNames;
    }

    [DllImport("vulkan-1.dll", EntryPoint = "vkCreateInstance",
        ExactSpelling = true, CallingConvention = CallingConvention.Winapi)]
    private static extern int VkCreateInstance(
        ref VkInstanceCreateInfo createInfo,
        IntPtr allocator,
        out IntPtr instance);

    [DllImport("vulkan-1.dll", EntryPoint = "vkEnumeratePhysicalDevices",
        ExactSpelling = true, CallingConvention = CallingConvention.Winapi)]
    private static extern int VkEnumeratePhysicalDevices(
        IntPtr instance,
        ref uint deviceCount,
        IntPtr devices);

    [DllImport("vulkan-1.dll", EntryPoint = "vkDestroyInstance",
        ExactSpelling = true, CallingConvention = CallingConvention.Winapi)]
    private static extern void VkDestroyInstance(IntPtr instance, IntPtr allocator);

    /// <summary>Trả true khi Vulkan loader tạo được instance và phát hiện ít nhất một GPU.</summary>
    public static bool IsAvailable(out string reason)
    {
        IntPtr instance = IntPtr.Zero;
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                reason = "Vulkan probe này chỉ hỗ trợ Windows.";
                return false;
            }

            if (IntPtr.Size != 8)
            {
                reason = "Cần tiến trình Windows x64 để kiểm tra VkInstanceCreateInfo 64 byte.";
                return false;
            }

            var structSize = Marshal.SizeOf<VkInstanceCreateInfo>();
            if (structSize != 64)
            {
                reason = $"Kích thước VkInstanceCreateInfo không hợp lệ: {structSize} byte (cần 64).";
                return false;
            }

            var createInfo = new VkInstanceCreateInfo
            {
                sType = VkStructureTypeInstanceCreateInfo,
                pNext = IntPtr.Zero,
                flags = 0,
                pApplicationInfo = IntPtr.Zero,
                enabledLayerCount = 0,
                ppEnabledLayerNames = IntPtr.Zero,
                enabledExtensionCount = 0,
                ppEnabledExtensionNames = IntPtr.Zero
            };

            var createResult = VkCreateInstance(ref createInfo, IntPtr.Zero, out instance);
            if (createResult != VkSuccess || instance == IntPtr.Zero)
            {
                reason = $"vkCreateInstance thất bại ({DescribeResult(createResult)}).";
                return false;
            }

            uint deviceCount = 0;
            var enumerateResult = VkEnumeratePhysicalDevices(instance, ref deviceCount, IntPtr.Zero);
            if (enumerateResult != VkSuccess)
            {
                reason = $"vkEnumeratePhysicalDevices thất bại ({DescribeResult(enumerateResult)}).";
                return false;
            }

            if (deviceCount == 0)
            {
                reason = "Vulkan loader có mặt nhưng không phát hiện GPU hỗ trợ Vulkan.";
                return false;
            }

            reason = $"Vulkan sẵn sàng; phát hiện {deviceCount} thiết bị vật lý.";
            return true;
        }
        catch (DllNotFoundException ex)
        {
            reason = "Không tìm thấy Vulkan Runtime (vulkan-1.dll): " + ex.Message;
            return false;
        }
        catch (EntryPointNotFoundException ex)
        {
            reason = "Vulkan Runtime thiếu hàm cần thiết: " + ex.Message;
            return false;
        }
        catch (BadImageFormatException ex)
        {
            reason = "Vulkan Runtime không tương thích kiến trúc tiến trình: " + ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            reason = $"Không thể kiểm tra Vulkan ({ex.GetType().Name}): {ex.Message}";
            return false;
        }
        finally
        {
            if (instance != IntPtr.Zero)
            {
                try { VkDestroyInstance(instance, IntPtr.Zero); }
                catch { /* probe không được làm sập launcher khi driver lỗi lúc giải phóng */ }
            }
        }
    }

    private static string DescribeResult(int result)
    {
        var name = result switch
        {
            -1 => "VK_ERROR_OUT_OF_HOST_MEMORY",
            -2 => "VK_ERROR_OUT_OF_DEVICE_MEMORY",
            -3 => "VK_ERROR_INITIALIZATION_FAILED",
            -4 => "VK_ERROR_DEVICE_LOST",
            -5 => "VK_ERROR_MEMORY_MAP_FAILED",
            -6 => "VK_ERROR_LAYER_NOT_PRESENT",
            -7 => "VK_ERROR_EXTENSION_NOT_PRESENT",
            -8 => "VK_ERROR_FEATURE_NOT_PRESENT",
            -9 => "VK_ERROR_INCOMPATIBLE_DRIVER",
            -10 => "VK_ERROR_TOO_MANY_OBJECTS",
            -11 => "VK_ERROR_FORMAT_NOT_SUPPORTED",
            -12 => "VK_ERROR_FRAGMENTED_POOL",
            -13 => "VK_ERROR_UNKNOWN",
            _ => "VK_RESULT_UNKNOWN"
        };
        return $"{name} (VkResult {result})";
    }
}
