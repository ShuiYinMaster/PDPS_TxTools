"""Deterministic nested sampling schedules; larger budgets retain the baseline."""
import numpy as np


def evenly(items,limit):
    if not items or limit<=0: return []
    if len(items)<=limit: return list(items)
    if limit==1: return [items[len(items)//2]]
    return [items[(i*(len(items)-1))//(limit-1)] for i in range(limit)]


def legacy_samples(mesh,limit=512):
    total=len(mesh.vertices)+4*len(mesh.triangles)
    indices=range(total) if total<=limit else [(i*(total-1))//(limit-1) for i in range(limit)]
    samples=[]
    for index in indices:
        if index<len(mesh.vertices): samples.append(mesh.vertices[index]); continue
        tri_index,kind=divmod(index-len(mesh.vertices),4)
        points=[mesh.vertices[i] for i in mesh.triangles[tri_index]]
        if kind==0: samples.append(tuple(sum(p[k] for p in points)/3 for k in range(3)))
        else:
            a,b=((0,1),(1,2),(2,0))[kind-1]
            samples.append(tuple((points[a][k]+points[b][k])/2 for k in range(3)))
    return samples


def source_samples(mesh,limit):
    baseline=min(512,limit)
    samples=legacy_samples(mesh,baseline)
    extra=limit-baseline
    if extra<=0: return samples
    xyz=np.asarray(mesh.vertices,dtype=np.float64)
    corners=xyz[np.asarray(mesh.triangles,dtype=np.int64)]
    areas=np.linalg.norm(np.cross(corners[:,1]-corners[:,0],corners[:,2]-corners[:,0]),axis=1)
    cumulative=np.cumsum(areas)
    if cumulative[-1]<=0: raise ValueError('Source mesh has no area')
    n=min(len(corners),extra//3)
    chosen=np.searchsorted(cumulative,(np.arange(n)+.5)*cumulative[-1]/n) if n else np.array([],dtype=int)
    samples+=evenly(mesh.vertices,extra-2*n)
    samples+=[tuple(p) for p in np.mean(corners[chosen],axis=1)]
    samples+=[tuple((p[0]+p[1])/2) for p in corners[chosen]]
    return samples
