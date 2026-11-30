using UnityEngine;

namespace WEG.W22
{
    /// <summary>
    /// Marca um ponto de encaixe que só existe numa forma construtiva (ex.: tampa com flange no B35T).
    /// O gerenciador liga ou desliga o objeto conforme o pedido que está na estação.
    /// </summary>
    public class W22VariantOnly : MonoBehaviour
    {
        public W22Mounting mounting;
    }
}
