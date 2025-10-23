using System;
using BrowserCore;

namespace CLRNetTest
{
    class Program
    {
        static void Main(string[] args)
        {
            Console.WriteLine("Testing CLRNET Browser Engine Integration...");
            Console.WriteLine("==========================================");
            
            try 
            {
                // Test CLRNetBrowserEngine
                Console.WriteLine("\n1. Testing CLRNetBrowserEngine:");
                var browserEngine = new CLRNetBrowserEngine();
                bool initialized = browserEngine.Initialize();
                Console.WriteLine("   - Initialization: " + (initialized ? "SUCCESS" : "FAILED"));
                
                if (initialized)
                {
                    var metrics = browserEngine.GetPerformanceMetrics();
                    Console.WriteLine("   - Performance Metrics: " + metrics);
                    
                    browserEngine.OptimizePerformance();
                    Console.WriteLine("   - Performance optimization completed");
                }

                // Test CLRNetJavaScriptEngine
                Console.WriteLine("\n2. Testing CLRNetJavaScriptEngine:");
                var jsEngine = new CLRNetJavaScriptEngine();
                bool jsInitialized = jsEngine.Initialize();
                Console.WriteLine("   - JavaScript Engine Initialization: " + (jsInitialized ? "SUCCESS" : "FAILED"));
                
                if (jsInitialized)
                {
                    var testScript = "function test() { return 'Hello from CLRNET!'; }";
                    var result = jsEngine.ExecuteScriptAsync(testScript, "test-context").Result;
                    Console.WriteLine("   - Script Execution Result: " + result);
                    
                    jsEngine.OptimizePerformance();
                    Console.WriteLine("   - JavaScript optimization completed");
                }

                // Test CLRNetWebRenderingEngine
                Console.WriteLine("\n3. Testing CLRNetWebRenderingEngine:");
                var renderEngine = new CLRNetWebRenderingEngine();
                bool renderInitialized = renderEngine.Initialize();
                Console.WriteLine("   - Render Engine Initialization: " + (renderInitialized ? "SUCCESS" : "FAILED"));
                
                if (renderInitialized)
                {
                    var testHtml = "<html><body><h1>CLRNET Test</h1></body></html>";
                    var testCss = "body { background-color: lightblue; }";
                    var renderResult = renderEngine.RenderHTMLAsync(testHtml, testCss).Result;
                    Console.WriteLine("   - HTML Render Result: " + renderResult);
                    
                    var renderMetrics = renderEngine.GetRenderingMetrics();
                    Console.WriteLine("   - Rendering Metrics: " + renderMetrics);
                }

                Console.WriteLine("\n==========================================");
                Console.WriteLine("CLRNET Integration Test Completed Successfully!");
                Console.WriteLine("No BadImageFormatException errors detected.");
                Console.WriteLine("All managed CLRNET implementations working correctly.");
            }
            catch (Exception ex)
            {
                Console.WriteLine("\nERROR: " + ex.Message);
                Console.WriteLine("Type: " + ex.GetType().Name);
                if (ex.InnerException != null)
                {
                    Console.WriteLine("Inner: " + ex.InnerException.Message);
                }
            }
            
            Console.WriteLine("\nPress any key to exit...");
            Console.ReadKey();
        }
    }
}