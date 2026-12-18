import csv, sys
a, b = sys.argv[1], sys.argv[2]
def load(p):
    with open(p, encoding="utf-8") as f:
        return list(csv.DictReader(f))
A, B = load(a), load(b)
print(f"python entries={len(A)} csharp entries={len(B)}")
n = min(len(A), len(B))
same_song = sum(1 for i in range(n) if A[i]["song_id"] == B[i]["song_id"])
same_cat = sum(1 for i in range(n) if A[i]["category_id"] == B[i]["category_id"] and A[i]["hour"] == B[i]["hour"])
same_viol = sum(1 for i in range(n) if A[i]["violations"] == B[i]["violations"])
def norm_score(s):
    try: return f"{float(s):.3f}"
    except: return s
same_score = sum(1 for i in range(n) if norm_score(A[i]["score"]) == norm_score(B[i]["score"]))
print(f"same hour+category: {same_cat}/{n}")
print(f"same song: {same_song}/{n}")
print(f"same score: {same_score}/{n}")
print(f"same violations: {same_viol}/{n}")
first = next((i for i in range(n) if A[i]["song_id"] != B[i]["song_id"]), None)
if first is not None:
    print("first divergence at index", first)
    for i in range(max(0, first - 2), min(n, first + 4)):
        print("  py:", A[i]); print("  cs:", B[i])
filledA = sum(1 for r in A if r["song_id"]); filledB = sum(1 for r in B if r["song_id"])
print(f"filled python={filledA} csharp={filledB}")
