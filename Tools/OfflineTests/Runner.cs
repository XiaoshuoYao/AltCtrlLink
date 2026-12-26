using System;
using System.Linq;
using System.Reflection;

// Minimal [Test] driver, so the editor tests can be run offline without Unity's Test Runner.
// It only understands [Test] on a public parameterless method of a public class.
public static class Runner
{
    public static int Main()
    {
        int pass = 0, fail = 0;
        foreach (Type t in Assembly.GetExecutingAssembly().GetTypes().OrderBy(x => x.FullName))
        {
            var tests = t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                         .Where(m => m.GetParameters().Length == 0 &&
                                     m.GetCustomAttributes()
                                      .Any(a => a.GetType().Name == "TestAttribute"))
                         .OrderBy(m => m.Name).ToList();
            if (tests.Count == 0) continue;

            Console.WriteLine("== " + t.FullName + " ==");
            foreach (MethodInfo m in tests)
            {
                try
                {
                    m.Invoke(Activator.CreateInstance(t), null);
                    pass++;
                    Console.WriteLine("  PASS " + m.Name);
                }
                catch (TargetInvocationException ex)
                {
                    fail++;
                    Console.WriteLine("  FAIL " + m.Name + "\n       " +
                                      ex.InnerException.Message.Replace("\n", "\n       "));
                }
            }
        }
        Console.WriteLine("\n" + pass + " passed, " + fail + " failed");
        return fail == 0 ? 0 : 1;
    }
}
