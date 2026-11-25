How to rebuild HashBoard-overview.pdf (all screenshots are test data from the screen check):
1. Run the screen check with the public modules loaded:  D:\Projects\HashBoard-Modules\check.ps1
   (it builds HashBoard, runs every check on throwaway data and leaves the pictures in HashBoard-Modules\check-out)
2. python make_phone_mock.py, then screenshot phone-mock.html with headless Chrome at 2x (window 390px wide) to phone-full.png
3. python prep_shots.py D:\Projects\HashBoard-Modules\check-out   (crops, and leaves out temp paths and the live attached-agent list)
4. chrome --headless=new --no-pdf-header-footer --print-to-pdf=..\HashBoard-overview.pdf HashBoard-overview.html
Check every image by eye before sharing: nothing private (paths with the user name, the private module, real sessions,
real people's names, this PC's tailnet name).
