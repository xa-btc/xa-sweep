"""Check touched project Markdown for accidental hard-wrapped prose."""
from pathlib import Path
import re

root = Path(__file__).absolute().parents[1]
issues = []
count = 0
for path in root.rglob("*.md"):
    if any(part in {".git", "bin", "obj", "backups", "release", "results"} for part in path.relative_to(root).parts):
        continue
    count += 1
    fence = False
    frontmatter = False
    previous_prose = False
    for number, line in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
        if number == 1 and line == "---":
            frontmatter = True
            continue
        if frontmatter:
            if line == "---":
                frontmatter = False
            continue
        if line.lstrip().startswith(("```", "~~~")):
            fence = not fence
            previous_prose = False
            continue
        if fence:
            continue
        structural = not line.strip() or bool(re.match(r"\s*(#|[-*+] |\d+\. |\||>|<|---$|    )", line))
        prose = not structural
        if prose and previous_prose:
            issues.append(f"{path.relative_to(root)}:{number}: possible prose wrap")
        previous_prose = prose
if issues:
    raise SystemExit("\n".join(issues))
print(f"MARKDOWN_FILES={count} ACCIDENTAL_PROSE_WRAPS=0")
