from pathlib import Path
from pygments import lex
from pygments.lexers.dotnet import CSharpLexer
from pygments.token import Token
import sys
root=Path(__file__).resolve().parents[1]
files=sorted((root/'src').rglob('*.cs'))+sorted((root/'tests/Cla.Tests').rglob('*.cs'))
failed=[]
for p in files:
    for typ,val in lex(p.read_text(encoding='utf-8'),CSharpLexer()):
        if typ in Token.Error:
            failed.append(f'{p}: lexer error {val!r}')
            break
if failed:
    print('\n'.join('FAIL '+x for x in failed));sys.exit(1)
print(f'PASS  C# lexical scan: {len(files)} files')
