using UnityEngine;
using System.Collections.Generic;
using System.Collections;

public class Breath : MonoBehaviour {
    [Header("面部控制 (自动眨眼)")]
    public SkinnedMeshRenderer faceMesh; 
    public int blinkIndex = 9;

    [Header("核心躯干骨骼")]
    public Transform torsoBone; 
    public Transform leftUpperArmBone; 
    public Transform rightUpperArmBone; 
    
    [Header("专属胸部骨骼 (防上肢摇摆的核心)")]
    public Transform leftBreastBone; 
    public Transform rightBreastBone; 

    [Header("呼吸节奏")]
    public float breatheSpeed = 1.5f;
    [Range(0f, 2f)]
    public float breathIntensity = 1f;

    [Header("躯干微动")]
    public Vector3 torsoRotateAxis = new Vector3(1, 0, 0);
    public float torsoRotateAngle = 0.5f; 

    [Header("胸部独立膨胀")]
    public float breastExpandAmount = 0.015f; 

    [Header("手臂微扩张")]
    public Vector3 armExpandAxis = new Vector3(0, 0, 1);
    public float armExpandAngle = 1.5f;

    [Header("头发飘逸")]
    public Transform[] hairBones;
    public Vector3 hairSwayAxis = new Vector3(0, 1, 0);
    public float hairSwayAngle = 4.0f;
    public float hairSwaySpeed = 1.2f;
    public float hairSwayDelay = 0.22f;
    public float hairSwayRandomness = 0.5f;

    [Header("裙摆微动 (高级链式波浪)")]
    public Transform[] skirtBones; // 依然只拖入最上层的 16 根骨骼即可
    public Vector3 skirtSwayAxis = new Vector3(1, 0, 0); 
    public float skirtSwayAngle = 2.0f; 
    public float skirtSwaySpeed = 1.0f; 
    public float skirtHorizontalDelay = 0.3f; // 横向（绕腰一圈）的波浪延迟
    public float skirtVerticalDelay = 0.4f;   // 纵向（裙腰到裙底）的布料柔软延迟
    [Range(1f, 3f)]
    public float skirtWhipMultiplier = 1.5f;  // 越靠下的骨骼，摆动幅度越大

    // 内部类：存储每一条裙摆链
    private class SkirtChain {
        public List<Transform> bones = new List<Transform>();
        public List<Quaternion> initialRots = new List<Quaternion>();
    }
    private List<SkirtChain> _skirtChains = new List<SkirtChain>();

    private Quaternion _initialTorsoRot;
    private Quaternion _initialLeftArmRot;
    private Quaternion _initialRightArmRot;
    private Vector3 _initialLeftBreastScale;
    private Vector3 _initialRightBreastScale;
    
    private Quaternion[] _initialHairRots;
    private float[] _hairPhaseOffsets;

    void Start() {
        if (torsoBone != null) _initialTorsoRot = torsoBone.localRotation;
        if (leftUpperArmBone != null) _initialLeftArmRot = leftUpperArmBone.localRotation;
        if (rightUpperArmBone != null) _initialRightArmRot = rightUpperArmBone.localRotation;
        
        if (leftBreastBone != null) _initialLeftBreastScale = leftBreastBone.localScale;
        if (rightBreastBone != null) _initialRightBreastScale = rightBreastBone.localScale;

        SetupHairCache();
        SetupSkirtChains(); // 自动构建裙摆骨骼树
        StartCoroutine(BlinkRoutine());
    }

    void LateUpdate() {
        float wave = Mathf.Sin(Time.time * breatheSpeed);
        float inhale01 = (wave + 1f) * 0.5f;
        float intensity = Mathf.Max(0f, breathIntensity);

        if (torsoBone != null) {
            Vector3 offset = torsoRotateAxis.normalized * (wave * torsoRotateAngle * intensity);
            torsoBone.localRotation = _initialTorsoRot * Quaternion.Euler(offset);
        }

        if (leftBreastBone != null) {
            Vector3 scaleOffset = new Vector3(breastExpandAmount, breastExpandAmount, breastExpandAmount) * (wave * intensity);
            leftBreastBone.localScale = _initialLeftBreastScale + scaleOffset;
        }
        if (rightBreastBone != null) {
            Vector3 scaleOffset = new Vector3(breastExpandAmount, breastExpandAmount, breastExpandAmount) * (wave * intensity);
            rightBreastBone.localScale = _initialRightBreastScale + scaleOffset;
        }

        if (leftUpperArmBone != null) {
            Vector3 leftArmOffset = armExpandAxis.normalized * (-armExpandAngle * inhale01 * intensity);
            leftUpperArmBone.localRotation = _initialLeftArmRot * Quaternion.Euler(leftArmOffset);
        }
        if (rightUpperArmBone != null) {
            Vector3 rightArmOffset = armExpandAxis.normalized * (armExpandAngle * inhale01 * intensity);
            rightUpperArmBone.localRotation = _initialRightArmRot * Quaternion.Euler(rightArmOffset);
        }

        UpdateHairSway(intensity);
        UpdateSkirtSway(intensity);
    }

    void SetupHairCache() {
        if (hairBones == null || hairBones.Length == 0) return;
        _initialHairRots = new Quaternion[hairBones.Length];
        _hairPhaseOffsets = new float[hairBones.Length];
        for (int i = 0; i < hairBones.Length; i++) {
            if (hairBones[i] != null) _initialHairRots[i] = hairBones[i].localRotation;
            _hairPhaseOffsets[i] = Random.Range(-Mathf.PI, Mathf.PI);
        }
    }

    void UpdateHairSway(float intensity) {
        if (_initialHairRots == null || hairBones == null) return;
        Vector3 axis = hairSwayAxis.normalized;
        for (int i = 0; i < hairBones.Length; i++) {
            if (hairBones[i] == null) continue;
            float phase = (Time.time * breatheSpeed) - (i * hairSwayDelay) + _hairPhaseOffsets[i];
            float primary = Mathf.Sin(phase) * hairSwayAngle;
            float secondary = Mathf.Sin(phase * 1.7f) * (hairSwayAngle * hairSwayRandomness * 0.35f);
            float totalAngle = (primary + secondary) * intensity;
            hairBones[i].localRotation = _initialHairRots[i] * Quaternion.Euler(axis * totalAngle);
        }
    }

    // 核心升级：自动读取裙子细分骨骼
    void SetupSkirtChains() {
        if (skirtBones == null || skirtBones.Length == 0) return;
        
        for (int i = 0; i < skirtBones.Length; i++) {
            if (skirtBones[i] == null) continue;
            
            SkirtChain chain = new SkirtChain();
            Transform currentBone = skirtBones[i];
            
            // 自动向下遍历所有子骨骼，直到末端
            while (currentBone != null) {
                chain.bones.Add(currentBone);
                chain.initialRots.Add(currentBone.localRotation);
                
                // 假设骨骼链是线性的，取第一个子节点作为下一节
                if (currentBone.childCount > 0) {
                    currentBone = currentBone.GetChild(0);
                } else {
                    currentBone = null; 
                }
            }
            _skirtChains.Add(chain);
        }
    }

    void UpdateSkirtSway(float intensity) {
        if (_skirtChains.Count == 0) return;
        Vector3 axis = skirtSwayAxis.normalized;
        
        for (int i = 0; i < _skirtChains.Count; i++) {
            var chain = _skirtChains[i];
            for (int j = 0; j < chain.bones.Count; j++) {
                // i 代表横向（第几条裙摆），j 代表纵向（这根骨骼在链条的第几节）
                float phase = (Time.time * breatheSpeed * skirtSwaySpeed) 
                              - (i * skirtHorizontalDelay) 
                              - (j * skirtVerticalDelay); // 纵向延迟产生柔软感
                
                // 越靠近裙底（j 越大），摆动幅度由于杠杆原理可以适当放大
                float currentAngle = skirtSwayAngle * (1f + (j * skirtWhipMultiplier * 0.2f));
                
                float angle = Mathf.Sin(phase) * currentAngle * intensity;
                chain.bones[j].localRotation = chain.initialRots[j] * Quaternion.Euler(axis * angle);
            }
        }
    }

    IEnumerator BlinkRoutine() {
        while (true) {
            yield return new WaitForSeconds(Random.Range(1.0f, 2.5f));
            if (faceMesh != null) faceMesh.SetBlendShapeWeight(blinkIndex, 100);
            yield return new WaitForSeconds(0.2f);
            if (faceMesh != null) faceMesh.SetBlendShapeWeight(blinkIndex, 0);
            if (Random.value < 0.2f) {
                yield return new WaitForSeconds(0.05f);
                if (faceMesh != null) faceMesh.SetBlendShapeWeight(blinkIndex, 100);
                yield return new WaitForSeconds(0.1f);
                if (faceMesh != null) faceMesh.SetBlendShapeWeight(blinkIndex, 0);
            }
        }
    }
}