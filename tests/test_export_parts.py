"""export_parts naming, with stub documents: runs without Inventor."""

from types import SimpleNamespace

from inventor_mcp import modeling


class Coll(list):
    Count = property(len)

    def Item(self, i):
        return self[i - 1]


def part(path):
    return SimpleNamespace(DocumentType=modeling.K_PART, FullFileName=path,
                           SaveAs=lambda target, copy: open(target, "w").close())


def test_parts_with_the_same_name_get_their_own_files(tmp_path):
    out_dir = tmp_path / "out"
    asm = SimpleNamespace(
        DocumentType=modeling.K_ASSEMBLY,
        ComponentDefinition=SimpleNamespace(Occurrences=SimpleNamespace(AllLeafOccurrences=Coll())),
        AllReferencedDocuments=Coll([part(str(tmp_path / sub / "Gusset.ipt")) for sub in ("shooter", "intake")]),
    )
    out = modeling.export_parts(None, asm, str(out_dir))
    assert out["written"] == 2 and not out["skipped"]
    assert sorted(f.name for f in out_dir.iterdir()) == ["Gusset.stp", "Gusset_2.stp"]
    # a second run without overwrite skips both, it doesn't merge them
    again = modeling.export_parts(None, asm, str(out_dir))
    assert again["written"] == 0 and len(again["skipped"]) == 2
