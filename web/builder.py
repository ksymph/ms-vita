"""Direct-Mono example for the default Radical browser builder."""
from pathlib import Path


def setup():
    """Install port-specific codecs or import hooks here."""


def prepare(game, out, build):
    """Return VPK paths mapped to files inside /game or /out.

    Edit the selection and destination to match the port's radical-game.txt.
    Large originals stream directly from the selected folder.
    """
    folders = list(Path(game).glob("*_Data"))
    if len(folders) != 1:
        raise ValueError("Expected one Unity data directory")
    data = folders[0]
    entries = {}
    for path in sorted(data.rglob("*")):
        relative = path.relative_to(data)
        if relative.parts[0] in {"Managed", "Plugins", "il2cpp_data"} or not path.is_file():
            continue
        entries["Data/" + relative.as_posix()] = path.as_posix()
    if not entries:
        raise ValueError("No Unity data files found")
    return entries
