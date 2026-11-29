using TACTLib;
using TACTLib.Client;

namespace TACTLibTest
{
    internal static class Program
    {
        public static void Main(string[] args)
        {
            Logger.RegisterBasic();

            ClientHandler onlineClientHandler = new ClientHandler(args[0], new ClientCreateArgs
            {
                Product = "hero",
                UseContainer = true,
                LoadSupportKeyring = true
            });
            Logger.Info("LOAD", onlineClientHandler.Product.ToString("G"));
        }
    }
}