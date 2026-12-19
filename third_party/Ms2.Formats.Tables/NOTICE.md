# Ms2.Formats.Tables

The `.cs` files in this folder are copied unchanged from MS2Godot (https://github.com/riyukuro/MS2Godot), folder
`src/Ms2.Formats/Tables`, at the commit named in `SOURCE`. MS2Godot is licensed under the GNU Affero General Public
License v3.0, the same licence as this server (see `LICENSE` at the repository root), so the files keep that licence
here. `Ms2.Formats.Tables.csproj` and `.editorconfig` belong to this repository.

The files read the client's own table files (`Xml.m2d`) the way the MapleStory 2 client's loaders do; they contain no
client data. They need nothing but the .NET base library (System.Xml.Linq).

To take a newer version, run `tools/ms2formats/sync-tables.sh <MS2Godot checkout> <commit>`; it copies the files of that
commit and writes `SOURCE`. Changes go to MS2Godot first, so both projects read the tables the same way.
