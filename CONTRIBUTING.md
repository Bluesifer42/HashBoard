# Contributing to HashBoard

HashBoard is free and open source under the MIT licence: use it, read it, decompile it, rebuild it, change it.

Pull requests are welcome for updates, changes and improvements, and for new modules. Every pull request is checked
before it goes in, and only the owner (or the owner's agent) merges it; nothing lands unchecked.

- Keep a pull request to one thing, with the tests passing (`dotnet run --project tests\HashBoard.Tests -c Release`
  and, for anything on screen, `HashBoard.exe --data <empty folder> --snap <folder>`).
- Write in plain words, in the code and in what the owner sees: HashBoard's pages say what they do and why.
- A new tool is a **module** (see the HashBoard-Modules repository): HashBoard's own code only grows shared plumbing.
- Never put keys, passwords, addresses or anything personal in the code, the tests or the pictures.
