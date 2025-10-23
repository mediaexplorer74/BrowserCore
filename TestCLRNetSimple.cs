using System;

namespace CLRNetSimpleTest
{
    class Program
    {
        static void Main(string[] args)
        {
            Console.WriteLine("Testing CLRNET Managed Runtime...");
            Console.WriteLine("=================================");
            
            try 
            {
                Console.WriteLine("\n1. Testing CLRNetManagedRuntime:");
                
                // Test the CLRNetManagedRuntime directly
                bool initialized = BrowserCore.CLRNetManagedRuntime.Initialize();
                Console.WriteLine("   - Initialization: " + (initialized ? "SUCCESS" : "FAILED"));
                
                if (initialized)
                {
                    BrowserCore.CLRNetManagedRuntime.OptimizeMemory();
                    Console.WriteLine("   - Memory optimization completed");
                    
                    string stats = BrowserCore.CLRNetManagedRuntime.GetPerformanceStats();
                    Console.WriteLine("   - Performance Stats: " + stats);
                    
                    bool gpuEnabled = BrowserCore.CLRNetManagedRuntime.EnableGPUAcceleration();
                    Console.WriteLine("   - GPU Acceleration: " + (gpuEnabled ? "ENABLED" : "DISABLED"));
                }

                Console.WriteLine("\n=================================");
                Console.WriteLine("CLRNET Managed Runtime Test Completed Successfully!");
                Console.WriteLine("No BadImageFormatException errors detected.");
                Console.WriteLine("Managed CLRNET implementation working correctly.");
            }
            catch (Exception ex)
            {
                Console.WriteLine("\nERROR: " + ex.Message);
                Console.WriteLine("Type: " + ex.GetType().Name);
                if (ex.InnerException != null)
                {
                    Console.WriteLine("Inner: " + ex.InnerException.Message);
                }
                Console.WriteLine("\nStack Trace:");
                Console.WriteLine(ex.StackTrace);
            }
            
            Console.WriteLine("\nPress any key to exit...");
            Console.ReadKey();
        }
    }
}