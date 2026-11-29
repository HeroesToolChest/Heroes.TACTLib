# Heroes.TACTLib [![Heroes.TACTLib](https://github.com/HeroesToolChest/Heroes.TACTLib/actions/workflows/dotnet.yml/badge.svg)](https://github.com/HeroesToolChest/Heroes.TACTLib/actions/workflows/dotnet.yml)

A fork of [TACTLib](https://github.com/overtools/TACTLib) that only loads Heroes of the Storm. Passing any other product throws a `NotSupportedException`.

### License: MIT

----

### Usage:
#### Creating a ClientHandler
The ClientHandler is the base object that controls the CAS(C). 

The path passed to ClientHandler should be the *base path* of the game install. E.g. where the game executables are. Upon creation, the client handler will load everything required for CASC operation.
```cs
string path = @"C:\Games\Heroes of the Storm";
ClientHandler clientHandler = new ClientHandler(path, new ClientCreateArgs());

var mndx = (ProductHandler_MNDX)clientHandler.ProductHandler!;
foreach (MNDXEntry entry in mndx.Entries) {
    using Stream? stream = mndx.OpenFile(entry);
}
```

### Logging:
Logging is handled through the TACTLib.Logger class. It has events that are triggered by TACTLib during runtime.
Basic logging can be enabled by using TACTLib.Logger.RegisterBasic. That method also serves as an example of how to do custom logging. (see [Logger.cs](https://github.com/overtools/TACTLib/blob/master/TACTLib/Logger.cs))

```cs
// enables the default basic logger. should be called *before* creating the client
Logger.RegisterBasic();
```

## We can't wait to see the amazing things you will do with it
