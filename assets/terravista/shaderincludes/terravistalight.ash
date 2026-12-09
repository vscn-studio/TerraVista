// Reserve the game's near transparency weights. Compress only the distant
// weighting coordinate so even a 0.001-alpha layer survives the OIT resolve.
float horizonBlendDepth(float clipDepth) {
    float tail=max(clipDepth-128.0,0.0);
    return min(max(clipDepth,0.0),128.0)+72.0*(tail/(tail+72.0));
}
