"""Capture the localization note returned by the upstream single-image inference."""
import json
import re


class LocalizationCapture:
    def __init__(self, upstream_parse):
        self.upstream_parse = upstream_parse
        self.note = None

    def __call__(self, text, x_factor, y_factor):
        self.note = None
        try:
            bbox, points, note = self.upstream_parse(text, x_factor, y_factor)
        except UnboundLocalError as error:
            # In the pinned upstream version, valid box/points without a note
            # leave the third return variable unassigned. Do not invent a note
            # or hide missing/invalid coordinates. Recover only that case.
            if "'think_text'" not in str(error):
                raise
            match = re.search(r'{[^}]+}', text)
            if match is None:
                raise ValueError('GRASP 未返回有效定位框') from error
            fields = json.loads(match.group())
            box = next(v for k,v in fields.items() if 'bbox' in k.lower())
            pts = [v for k,v in fields.items() if 'points' in k.lower()][:2]
            if len(box)!=4 or len(pts)!=2 or any(len(p)!=2 for p in pts):
                raise ValueError('GRASP 未返回有效定位框或定位点') from error
            scales = (x_factor, y_factor)
            bbox = [round(int(v)*scales[i%2]) for i,v in enumerate(box)]
            points = [[round(int(v)*scales[i]) for i,v in enumerate(p)] for p in pts]
            # A literal '<' in the prose also defeats upstream's [^<]+ pattern.
            # Only recover text between actual complete delimiters, never logs.
            tagged = re.search(r'<think>(.*?)</think>',text,re.DOTALL)
            note = tagged.group(1) if tagged else None
        self.note = note if isinstance(note,str) and note.strip() else None
        return bbox, points, note

    def report(self):
        return {'source': 'grasp_localization', 'basis': self.note}
