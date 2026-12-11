import sys
import zipfile

apk = sys.argv[1]
dex = sys.argv[2]
with zipfile.ZipFile(apk, "a", zipfile.ZIP_DEFLATED) as z:
    names = set(z.namelist())
    if "classes.dex" in names:
        raise SystemExit("classes.dex already exists")
    z.write(dex, "classes.dex")
print("added classes.dex")
