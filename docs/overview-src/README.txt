How to rebuild HashBoard-overview.pdf (all screenshots are test data from the screen check):
1. Run the screen check:  HashBoard.exe --data <scratch>\snapdata --snap <this folder>\shots
2. python make_phone_mock.py, then screenshot phone-mock.html with headless Chrome at 2x (body width 390px) to phone-full.png
3. python prep_shots.py   (removes the private module's sidebar entry, temp paths and the live attached-agent list; crops)
4. chrome --headless=new --no-pdf-header-footer --print-to-pdf=..\HashBoard-overview.pdf HashBoard-overview.html
Check every image by eye before sharing: nothing private (paths with the user name, the private module, real sessions).
